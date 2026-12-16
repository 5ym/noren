using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Noren.E2E;

/// <summary>SMTP で受け取った 1 通。</summary>
/// <param name="Text">最初の text/plain パートを base64 から戻したもの。添付は入らない</param>
public sealed record Mail(string From, IReadOnlyList<string> To, string Subject, string Text, string Raw);

/// <summary>
/// 本物の IdP・Stripe・SMTP・chat の通知先の代わり。テストと同じプロセスに立てる。
/// アプリは環境変数しか見ないので、向き先を全部ここにすれば、アプリに e2e 用の分岐は要らない。
///
///   4174  偽 IdP (OIDC)・偽 Stripe の API・偽の決済画面・通知の受け口
///   4175  偽 SMTP
///
/// 本番のコードとは 1 行も共有しない (ここが壊れてもアプリは壊れない)。
/// </summary>
public static partial class Side
{
    public const int Port = 4174;
    public const int SmtpPort = 4175;
    public static readonly string Url = $"http://127.0.0.1:{Port}";
    public static readonly string Issuer = $"{Url}/idp";
    public const string ClientId = "noren-e2e";
    public const string ClientSecret = "shhh";

    /// <summary>偽の Turnstile の秘密と siteverify (本物の Cloudflare には登録しない)</summary>
    public const string TurnstileSecret = "turnstile-e2e";

    public static readonly string TurnstileVerify = $"{Url}/turnstile/siteverify";

    /// <summary>アプリの OIDC の戻り口 (Services/Oidc.cs の CallbackPath)</summary>
    static readonly string Callback = $"{AppHost.Url}/login/callback";

    /// <summary>買う人の OIDC の戻り口 (Services/BuyerOidc.cs の CallbackPath)</summary>
    static readonly string BuyerCallback = $"{AppHost.Url}/me/oidc/callback";

    /// <summary>saas の管理者の Google の戻り口 (auth. の窓口。Services/AdminLogin.cs)</summary>
    static readonly string SaasCallback = $"http://auth.{AppHost.SaasBase}/oidc/google";

    /// <summary>saas の管理者の Microsoft の戻り口</summary>
    static readonly string MsCallback = $"http://auth.{AppHost.SaasBase}/oidc/microsoft";

    /// <summary>saas の買う人の Google・Microsoft の戻り口 (Services/BuyerAuth.cs の CallbackPath)</summary>
    static readonly string BuyerGoogleCallback = $"http://auth.{AppHost.SaasBase}/oidc/buyer-google";
    static readonly string BuyerMsCallback = $"http://auth.{AppHost.SaasBase}/oidc/buyer-microsoft";

    /// <summary>偽の Microsoft (Entra ID の common の形)。設定に入れるのは MsAuthority、discovery の issuer は {tenantid} の形</summary>
    const string MsRoot = "/ms/common/v2.0";
    public static readonly string MsAuthority = Url + MsRoot;
    static readonly string MsTenantTemplate = $"{Url}/ms/{{tenantid}}/v2.0";
    public const string MsTid = "11111111-1111-1111-1111-111111111111";
    public const string MsOid = "22222222-2222-2222-2222-222222222222";

    static readonly RSA Key = RSA.Create(2048);
    const string Kid = "e2e";

    /// <summary>発行した code とそのログインの nonce・ロール・PKCE の challenge。token で引き換える</summary>
    static readonly ConcurrentDictionary<string, (string Nonce, string Role, string Challenge)> Codes = new();

    /// <summary>次のログインで id_token に載せるロール (admin / staff / none。none はロール無し)</summary>
    public static volatile string NextRole = "admin";

    /// <summary>次のログインで偽の Google の id_token に載せる、確かめたアドレス (saas の買う人。null なら載せない)</summary>
    public static volatile string? NextEmail;

    /// <summary>偽 Stripe が作った Checkout の Session</summary>
    static readonly ConcurrentDictionary<string, JsonObject> Sessions = new();

    /// <summary>偽 Stripe が v2 で作った連結アカウントと、登録を済ませたか (docs/saas.md の「PR 14」)。前もって入れたアカウント (acct_e2e_…) は登録済みとみなす</summary>
    static readonly ConcurrentDictionary<string, bool> Accounts = new();

    /// <summary>v2 のアカウントを作るときの Idempotency-Key と、作ったアカウント</summary>
    static readonly ConcurrentDictionary<string, string> AccountKeys = new();

    /// <summary>偽 Stripe の Charge (GET /v1/charges/{id} で返す)。キーはパス</summary>
    static readonly ConcurrentDictionary<string, JsonObject> Objects = new();

    /// <summary>偽 Stripe の手数料の請求書と credit note (customer_account ごと。docs/saas.md の「PR 15b」)。e2e が種を入れ、管理画面の一覧が読む</summary>
    static readonly ConcurrentDictionary<string, JsonArray> InvoicesOf = new();
    static readonly ConcurrentDictionary<string, JsonArray> CreditNotesOf = new();

    public static void PutInvoice(string account, JsonObject invoice) => InvoicesOf.AddOrUpdate(account, _ => [invoice.DeepClone()], (_, a) => { lock (a) a.Add(invoice.DeepClone()); return a; });

    public static void PutCreditNote(string account, JsonObject note) => CreditNotesOf.AddOrUpdate(account, _ => [note.DeepClone()], (_, a) => { lock (a) a.Add(note.DeepClone()); return a; });

    static readonly Lock Gate = new();
    static readonly List<Mail> MailBox = [];
    static readonly List<string> PostBox = [];

    static WebApplication? web;
    static TcpListener? smtp;

    public static IReadOnlyList<Mail> Mails()
    {
        lock (Gate) return [.. MailBox];
    }

    public static void ClearMails()
    {
        lock (Gate) MailBox.Clear();
    }

    /// <summary>通知先に届いた本文 (text)</summary>
    public static IReadOnlyList<string> Posts()
    {
        lock (Gate) return [.. PostBox];
    }

    public static void ClearPosts()
    {
        lock (Gate) PostBox.Clear();
    }

    /// <summary>偽 Stripe に Charge を置く (path は /v1/charges/ch_… など)</summary>
    public static void PutObject(string path, JsonObject obj) => Objects[path] = (JsonObject)obj.DeepClone();

    /// <summary>偽 Stripe に置いたものの今の写し (手数料を返したか など)</summary>
    public static JsonObject GetObject(string path)
    {
        var o = Objects[path];
        lock (o) return (JsonObject)o.DeepClone();
    }

    /// <summary>偽 Stripe の Session の写し</summary>
    public static JsonObject Session(string id) =>
        Sessions.TryGetValue(id, out var s) ? (JsonObject)s.DeepClone() : throw new InvalidOperationException($"no session {id}");

    /// <summary>偽 Stripe の Session を書き換える (払ったことにする など)。書き換えた後の写しを返す</summary>
    public static JsonObject PatchSession(string id, JsonObject patch)
    {
        var s = Sessions[id];
        lock (s)
        {
            foreach (var (k, v) in patch) s[k] = v?.DeepClone();
            return (JsonObject)s.DeepClone();
        }
    }

    public static async Task Start()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(Url);
        builder.Logging.ClearProviders();
        web = builder.Build();
        web.Run(Handle);
        await web.StartAsync();

        smtp = new TcpListener(IPAddress.Loopback, SmtpPort);
        smtp.Start();
        _ = Task.Run(AcceptSmtp);
    }

    public static async Task Stop()
    {
        smtp?.Stop();
        if (web is not null) await web.DisposeAsync();
    }

    static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static string Enc(object v) => B64Url(JsonSerializer.SerializeToUtf8Bytes(v));

    static string IdToken(object claims)
    {
        var head = Enc(new { alg = "RS256", kid = Kid, typ = "JWT" });
        var body = Enc(claims);
        var sig = Key.SignData(Encoding.ASCII.GetBytes($"{head}.{body}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{head}.{body}.{B64Url(sig)}";
    }

    static async Task<string> Body(HttpRequest req)
    {
        using var reader = new StreamReader(req.Body, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    static Task Text(HttpContext http, string text, int status = 200, string type = "text/plain; charset=utf-8")
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = type;
        return http.Response.WriteAsync(text);
    }

    static Task Json(HttpContext http, object value, int status = 200)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(value);
    }

    /// <summary>偽の Cloudflare の API の根 (CLOUDFLARE_API_URL) と、ゾーンの Custom Hostnames の口</summary>
    public static readonly string CloudflareApi = $"{Url}/cf";
    const string CloudflareRoot = "/cf/zones/zone-e2e/custom_hostnames";

    /// <summary>偽の DNS over HTTPS (DNS_JSON_URL) と、そこが答える TXT (名前 → 値)</summary>
    public static readonly string DnsJson = $"{Url}/dns-query";
    public static readonly ConcurrentDictionary<string, string> Txt = new();

    /// <summary>偽の Cloudflare が持つ Custom Hostname (名前 → id)</summary>
    static readonly ConcurrentDictionary<string, string> CustomHostnames = new();

    static object Hostname(string name, string id) => new { id, hostname = name, status = "active", ssl = new { status = "active", method = "http", type = "dv" }, verification_errors = Array.Empty<string>() };

    static async Task CustomHostname(HttpContext http, string rest)
    {
        if (http.Request.Headers.Authorization != "Bearer cf-e2e")
        {
            await Json(http, new { success = false }, 403);
            return;
        }
        var method = http.Request.Method;
        if (rest == "" && HttpMethods.IsGet(method))
        {
            var exact = http.Request.Query["hostname.exact"].ToString();
            var found = CustomHostnames.TryGetValue(exact, out var id) ? new[] { Hostname(exact, id) } : [];
            await Json(http, new { success = true, result = found });
            return;
        }
        if (rest == "" && HttpMethods.IsPost(method))
        {
            var name = JsonNode.Parse(await Body(http.Request))!["hostname"]!.GetValue<string>();
            var id = Guid.NewGuid().ToString();
            if (!CustomHostnames.TryAdd(name, id))
            {
                await Json(http, new { success = false, errors = new[] { new { code = 1406, message = "Duplicate custom hostname found." } } }, 409);
                return;
            }
            await Json(http, new { success = true, result = Hostname(name, id) });
            return;
        }
        var target = CustomHostnames.FirstOrDefault(kv => "/" + kv.Value == rest);
        if (target.Key is null)
        {
            await Json(http, new { success = false }, 404);
            return;
        }
        if (HttpMethods.IsDelete(method)) CustomHostnames.TryRemove(target.Key, out _);
        await Json(http, new { success = true, result = Hostname(target.Key, target.Value) });
    }

    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    static async Task Handle(HttpContext http)
    {
        var req = http.Request;
        var p = req.Path.Value ?? "";
        // 偽の Microsoft (Entra ID の common の形) は偽 IdP と同じ口で、発行元・鍵の issuer・tid と oid だけが違う
        var ms = p.StartsWith(MsRoot + "/", StringComparison.Ordinal);
        if (ms) p = "/idp" + p[MsRoot.Length..];
        var issuer = ms ? MsAuthority : Issuer;
        var q = req.Query;
        // ---- 偽の Cloudflare の Custom Hostnames と DNS over HTTPS (docs/saas.md の「PR 18」)。作ったものはすぐ有効 ----
        if (p.StartsWith(CloudflareRoot, StringComparison.Ordinal))
        {
            await CustomHostname(http, p[CloudflareRoot.Length..]);
            return;
        }
        if (p == "/dns-query")
        {
            var name = q["name"].ToString();
            // 本物と同じ大文字の名前 (Json は camelCase にするので JsonObject で組む)
            var answers = new JsonArray();
            if (Txt.TryGetValue(name, out var value)) answers.Add(new JsonObject { ["name"] = name, ["type"] = 16, ["TTL"] = 60, ["data"] = $"\"{value}\"" });
            await Text(http, new JsonObject { ["Status"] = 0, ["Answer"] = answers }.ToJsonString(), type: "application/dns-json");
            return;
        }
        switch (p)
        {
            // ---- 偽 IdP: 認可コードフロー + PKCE を最小限に。画面は出さず、決めたロールで通す ----
            case "/idp/.well-known/openid-configuration":
                await Json(http, new
                {
                    issuer = ms ? MsTenantTemplate : Issuer,
                    authorization_endpoint = $"{issuer}/authorize",
                    token_endpoint = $"{issuer}/token",
                    jwks_uri = $"{issuer}/keys",
                });
                return;
            case "/idp/keys":
                {
                    var k = Key.ExportParameters(false);
                    if (ms)
                    {
                        await Json(http, new { keys = new[] { new { kty = "RSA", kid = Kid, alg = "RS256", use = "sig", n = B64Url(k.Modulus!), e = B64Url(k.Exponent!), issuer = MsTenantTemplate } } });
                        return;
                    }
                    await Json(http, new { keys = new[] { new { kty = "RSA", kid = Kid, alg = "RS256", use = "sig", n = B64Url(k.Modulus!), e = B64Url(k.Exponent!) } } });
                    return;
                }
            case "/idp/authorize":
                {
                    // 戻す先はアプリの戻り口だけ。違う redirect_uri は本物の IdP と同じく断る (送られてきた値へは飛ばさない)
                    var back = new[] { Callback, BuyerCallback, SaasCallback, MsCallback, BuyerGoogleCallback, BuyerMsCallback }.FirstOrDefault(c => q["redirect_uri"] == c);
                    if (back is null)
                    {
                        await Json(http, new { error = "invalid_request", error_description = "bad redirect_uri" }, 400);
                        return;
                    }
                    // state はアプリ (OpenIdConnect ハンドラ) の base64url だけを通す。戻り先に載せるのは固定の戻り口・自分で作った code・確かめた state だけ
                    var state = StateValue().Match(q["state"].ToString());
                    if (!state.Success)
                    {
                        await Json(http, new { error = "invalid_request", error_description = "bad state" }, 400);
                        return;
                    }
                    // 画面は出さない。すぐ code を持って戻す
                    var code = Guid.NewGuid().ToString("N");
                    Codes[code] = (q["nonce"].ToString(), NextRole, q["code_challenge"].ToString());
                    // 戻り口は固定なので常に同じホスト。戻り先を確かめたことを CodeQL に示す
                    var target = new Uri($"{back}?code={code}&state={state.Value}");
                    if (target.Host != new Uri(back).Host)
                    {
                        await Json(http, new { error = "invalid_request", error_description = "bad redirect" }, 400);
                        return;
                    }
                    http.Response.Redirect(target.AbsoluteUri);
                    return;
                }
            // ---- 偽の Turnstile の siteverify (saas の買う人のログインと報告の口)。答えが ok (ログイン) か ok-report (報告) で秘密が合えば通す ----
            case "/turnstile/siteverify" when HttpMethods.IsPost(req.Method):
                {
                    var form = await req.ReadFormAsync();
                    var response = form["response"].ToString();
                    var ok = form["secret"] == TurnstileSecret && response is "ok" or "ok-report";
                    await Json(http, new { success = ok, action = response == "ok-report" ? "report" : "buyer-login", hostname = "auth.localhost" });
                    return;
                }
            case "/idp/token" when HttpMethods.IsPost(req.Method):
                {
                    var form = await req.ReadFormAsync();
                    var found = Codes.TryRemove(form["code"].ToString(), out var login);
                    // PKCE (S256): 送られてきた verifier の SHA-256 が、認可のときの challenge と合うこと
                    var pkce = B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));
                    if (!found || form["client_secret"] != ClientSecret || login.Challenge == "" || pkce != login.Challenge)
                    {
                        await Json(http, new { error_description = "bad code" }, 400);
                        return;
                    }
                    // OIDC の仕様どおり access_token と token_type も返す (.NET の OpenIdConnect ハンドラは無いと断る)
                    await Json(http, new
                    {
                        access_token = Guid.NewGuid().ToString(),
                        token_type = "Bearer",
                        id_token = ms
                            ? IdToken(new
                            {
                                iss = MsTenantTemplate.Replace("{tenantid}", MsTid, StringComparison.Ordinal),
                                aud = ClientId,
                                sub = "pairwise-sub",
                                tid = MsTid,
                                oid = MsOid,
                                ver = "2.0",
                                name = "E2E Microsoft",
                                nonce = login.Nonce,
                                iat = Now,
                                exp = Now + 3600,
                            })
                            : IdToken(new
                            {
                                iss = Issuer,
                                aud = ClientId,
                                sub = $"e2e-{login.Role}",
                                name = login.Role == "staff" ? "E2E スタッフ" : "E2E 管理者",
                                nonce = login.Nonce,
                                iat = Now,
                                exp = Now + 3600,
                                roles = login.Role == "none" ? new[] { "reader" } : [login.Role],
                                email = NextEmail,
                                email_verified = NextEmail is not null,
                            }),
                    });
                    return;
                }
            // ---- 偽 Stripe。アプリの SDK が叩く API (/v1/…) ----
            case "/v1/checkout/sessions" when HttpMethods.IsPost(req.Method):
                await CreateSession(http);
                return;
            case "/v1/checkout/sessions" when HttpMethods.IsGet(req.Method):
                {
                    // PaymentIntent から Session を引く (返金のイベントから注文を探すとき)
                    var pi = req.Query["payment_intent"].ToString();
                    var data = new JsonArray();
                    foreach (var s in Sessions.Values)
                    {
                        lock (s)
                        {
                            if (s["payment_intent"]?.GetValue<string>() == pi) data.Add(s.DeepClone());
                        }
                    }
                    await Text(http, new JsonObject { ["object"] = "list", ["data"] = data }.ToJsonString(), type: "application/json");
                    return;
                }
            // ---- 偽 Stripe の v2 (プラットフォームの側。docs/saas.md の「PR 14」) ----
            case "/v2/core/accounts" when HttpMethods.IsPost(req.Method):
                {
                    var key = req.Headers["Idempotency-Key"].ToString();
                    var id = AccountKeys.GetOrAdd(key, _ => $"acct_e2e_new_{Guid.NewGuid():N}"[..28]);
                    Accounts.TryAdd(id, false);
                    await Json(http, new { id, @object = "v2.core.account" });
                    return;
                }
            case "/v2/core/account_links" when HttpMethods.IsPost(req.Method):
                {
                    var body = JsonNode.Parse(await Body(req))!;
                    var account = body["account"]!.GetValue<string>();
                    var back = body["use_case"]!["account_onboarding"]!["return_url"]!.GetValue<string>();
                    await Json(http, new { @object = "v2.core.account_link", account, url = $"{Url}/stripe/onboard/{account}?return={Uri.EscapeDataString(back)}" });
                    return;
                }
            // 手数料の請求書と credit note の一覧 (店の「決済」の画面。docs/saas.md の「PR 15b」)
            case "/v1/invoices" or "/v1/credit_notes" when HttpMethods.IsGet(req.Method):
                {
                    var store = p == "/v1/invoices" ? InvoicesOf : CreditNotesOf;
                    var status = req.Query["status"].ToString();
                    var data = new JsonArray();
                    if (store.TryGetValue(req.Query["customer_account"].ToString(), out var list))
                    {
                        lock (list)
                        {
                            foreach (var item in list)
                                if (status.Length == 0 || item?["status"]?.GetValue<string>() == status) data.Add(item!.DeepClone());
                        }
                    }
                    await Text(http, new JsonObject { ["object"] = "list", ["has_more"] = false, ["data"] = data }.ToJsonString(), type: "application/json");
                    return;
                }
            // charge の返金の一覧 (手数料を返す前に、決まっていない返金が無いかを見る。docs/saas.md の「PR 15」)。偽物ではいつも決まっている
            case "/v1/refunds" when HttpMethods.IsGet(req.Method):
                await Text(http, new JsonObject { ["object"] = "list", ["data"] = new JsonArray() }.ToJsonString(), type: "application/json");
                return;
            case "/hooks/notify" when HttpMethods.IsPost(req.Method):
                {
                    var post = JsonNode.Parse(await Body(req));
                    lock (Gate) PostBox.Add(post?["text"]?.GetValue<string>() ?? "");
                    await Text(http, "ok");
                    return;
                }
        }
        if (SessionPath().Match(p) is { Success: true } sm && HttpMethods.IsGet(req.Method))
        {
            // 連結アカウントの Session は、そのアカウント (Stripe-Account) でしか読めない (direct charges)
            if (Sessions.TryGetValue(sm.Groups[1].Value, out var s) && s["account"]?.GetValue<string>() == req.Headers["Stripe-Account"].FirstOrDefault())
            {
                string json;
                lock (s) json = s.ToJsonString();
                await Text(http, json, type: "application/json");
            }
            else await Json(http, new { error = new { type = "invalid_request_error", message = "No such session" } }, 404);
            return;
        }
        if (Objects.TryGetValue(p, out var stored) && HttpMethods.IsGet(req.Method))
        {
            await Text(http, stored.ToJsonString(), type: "application/json");
            return;
        }
        if (FeeRefundPath().Match(p) is { Success: true } fm && HttpMethods.IsPost(req.Method) && Objects.TryGetValue(fm.Groups[1].Value, out var fee))
        {
            // プラットフォームの手数料を返す (PutObject で置いた application fee を返したことにする)
            lock (fee)
            {
                fee["refunded"] = true;
                fee["amount_refunded"] = fee["amount"]?.DeepClone();
            }
            await Json(http, new { id = $"fr_{Guid.NewGuid():N}", @object = "fee_refund" });
            return;
        }
        if (PaymentIntentPath().Match(p) is { Success: true } pm && HttpMethods.IsGet(req.Method))
        {
            // コンビニ払いの払込期限。3 日後。手数料はその PaymentIntent の Session を作ったときの値
            var owner = Sessions.Values.FirstOrDefault(x => x["payment_intent"]?.GetValue<string>() == pm.Groups[1].Value);
            await Json(http, new
            {
                id = pm.Groups[1].Value,
                @object = "payment_intent",
                application_fee_amount = owner?["application_fee_amount"]?.GetValue<long>(),
                next_action = new { type = "konbini_display_details", konbini_display_details = new { expires_at = Now + 3 * 86400 } },
            });
            return;
        }
        if (AccountPath().Match(p) is { Success: true } am && HttpMethods.IsGet(req.Method))
        {
            // include が無ければ configuration を返さない (本物の v2 と同じ)
            var active = !Accounts.TryGetValue(am.Groups[1].Value, out var done) || done;
            object? configuration = req.Query["include[0]"] == "configuration.merchant"
                ? new { merchant = new { capabilities = new { card_payments = new { status = active ? "active" : "restricted" } } } }
                : null;
            await Json(http, new { id = am.Groups[1].Value, @object = "v2.core.account", configuration });
            return;
        }
        if (OnboardPath().Match(p) is { Success: true } om && HttpMethods.IsGet(req.Method))
        {
            // 偽の登録の画面。「登録を済ませる」でアカウントを決済できるようにし、戻り先へのリンクを出す
            var back = req.Query["return"].ToString();
            if (om.Groups[2].Success)
            {
                // 戻りはリンクで (偽物でも、受けた URL へそのまま転送しない)
                Accounts[om.Groups[1].Value] = true;
                await Text(http, $"""<!doctype html><html lang="ja"><title>偽の登録の画面</title><h1>登録が済みました</h1><a href="{System.Net.WebUtility.HtmlEncode(back)}">店に戻る</a></html>""", type: "text/html; charset=utf-8");
                return;
            }
            var done = $"/stripe/onboard/{om.Groups[1].Value}/done?return={Uri.EscapeDataString(back)}";
            await Text(http, $"""<!doctype html><html lang="ja"><title>偽の登録の画面</title><h1>偽の登録の画面</h1><a href="{System.Net.WebUtility.HtmlEncode(done)}">登録を済ませる</a></html>""", type: "text/html; charset=utf-8");
            return;
        }
        if (p.StartsWith("/stripe/pay/", StringComparison.Ordinal))
        {
            await Text(http, """<!doctype html><html lang="ja"><title>偽の決済画面</title><h1>偽の決済画面</h1></html>""", type: "text/html; charset=utf-8");
            return;
        }
        await Text(http, "not found", 404);
    }

    /// <summary>SDK は application/x-www-form-urlencoded の角かっこ記法で送ってくる</summary>
    static async Task CreateSession(HttpContext http)
    {
        // 登録を済ませていない連結アカウントでは決済を作れない (本物は 400)
        if (http.Request.Headers["Stripe-Account"].FirstOrDefault() is { } acct && Accounts.TryGetValue(acct, out var ready) && !ready)
        {
            await Json(http, new { error = new { type = "invalid_request_error", message = "This account cannot currently make charges." } }, 400);
            return;
        }
        var form = await http.Request.ReadFormAsync();
        long amount = 0;
        for (var i = 0; form.ContainsKey($"line_items[{i}][quantity]"); i++)
            amount += long.Parse(form[$"line_items[{i}][quantity]"]!, System.Globalization.CultureInfo.InvariantCulture)
                * long.Parse(form[$"line_items[{i}][price_data][unit_amount]"]!, System.Globalization.CultureInfo.InvariantCulture);
        var id = $"cs_test_{Guid.NewGuid():N}";
        var names = new JsonArray();
        foreach (var k in form.Keys.Where(k => LineItemName().IsMatch(k))) names.Add(form[k].ToString());
        var session = new JsonObject
        {
            ["id"] = id,
            ["object"] = "checkout.session",
            ["url"] = $"{Url}/stripe/pay/{id}",
            ["mode"] = "payment",
            ["payment_status"] = "unpaid",
            ["status"] = "open",
            ["amount_total"] = amount,
            ["currency"] = "jpy",
            ["payment_method_types"] = new JsonArray("card"),
            ["payment_intent"] = null,
            ["customer_details"] = null,
            ["client_reference_id"] = form["client_reference_id"].ToString(),
            ["metadata"] = new JsonObject
            {
                ["origin"] = form["metadata[origin]"].ToString(),
            },
            ["success_url"] = form["success_url"].ToString().Replace("{CHECKOUT_SESSION_ID}", id, StringComparison.Ordinal),
            ["cancel_url"] = form["cancel_url"].ToString(),
            ["line_items"] = names,
            // saas: 連結アカウント (Stripe-Account) と手数料 (docs/saas.md の「PR 13」)。偽の PaymentIntent が返す
            ["account"] = http.Request.Headers["Stripe-Account"].FirstOrDefault(),
            ["application_fee_amount"] = form.TryGetValue("payment_intent_data[application_fee_amount]", out var fee) ? long.Parse(fee!, System.Globalization.CultureInfo.InvariantCulture) : null,
        };
        Sessions[id] = session;
        await Text(http, session.ToJsonString(), type: "application/json");
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,4096}\z")]
    private static partial Regex StateValue();

    [GeneratedRegex(@"^/v1/checkout/sessions/([^/]+)$")]
    private static partial Regex SessionPath();

    [GeneratedRegex(@"^/v1/payment_intents/([^/]+)$")]
    private static partial Regex PaymentIntentPath();

    [GeneratedRegex(@"^(/v1/application_fees/fee_[A-Za-z0-9_]+)/refunds$")]
    private static partial Regex FeeRefundPath();

    [GeneratedRegex(@"^/v2/core/accounts/(acct_[A-Za-z0-9_]+)$")]
    private static partial Regex AccountPath();

    [GeneratedRegex(@"^/stripe/onboard/(acct_[A-Za-z0-9_]+)(/done)?$")]
    private static partial Regex OnboardPath();

    [GeneratedRegex(@"^line_items\[\d+\]\[price_data\]\[product_data\]\[name\]$")]
    private static partial Regex LineItemName();

    // ---- 偽 SMTP。AUTH LOGIN (secret) を受け、DATA を 1 通として記録する ----

    async static Task AcceptSmtp()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await smtp!.AcceptTcpClientAsync();
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                return;
            }
            _ = Task.Run(() => Converse(client));
        }
    }

    static async Task Converse(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var reader = new StreamReader(stream, new UTF8Encoding(false));
        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
        var inData = false;
        var from = "";
        var to = new List<string>();
        var data = new StringBuilder();
        var authStep = 0;
        await writer.WriteAsync("220 e2e ESMTP\r\n");
        while (await reader.ReadLineAsync() is { } line)
        {
            if (inData)
            {
                if (line == ".")
                {
                    inData = false;
                    var raw = data.ToString();
                    var subject = DecodeWord(SubjectLine().Match(raw) is { Success: true } m ? m.Groups[1].Value : "");
                    lock (Gate) MailBox.Add(new Mail(from, [.. to], subject, BodyText(raw), raw));
                    data.Clear();
                    to.Clear();
                    await writer.WriteAsync("250 2.0.0 queued\r\n");
                }
                else data.Append(line).Append("\r\n");
                continue;
            }
            var verb = line.Split(' ')[0].ToUpperInvariant();
            if (authStep == 1)
            {
                authStep = 2;
                await writer.WriteAsync("334 UGFzc3dvcmQ6\r\n");
            }
            else if (authStep == 2)
            {
                authStep = 0;
                await writer.WriteAsync(line == Convert.ToBase64String("secret"u8) ? "235 2.7.0 ok\r\n" : "535 5.7.3 no\r\n");
            }
            else if (verb is "EHLO" or "HELO") await writer.WriteAsync("250-e2e\r\n250-AUTH LOGIN\r\n250 SIZE 157286400\r\n");
            else if (line.Equals("AUTH LOGIN", StringComparison.OrdinalIgnoreCase))
            {
                authStep = 1;
                await writer.WriteAsync("334 VXNlcm5hbWU6\r\n");
            }
            else if (verb == "MAIL")
            {
                from = Angle().Match(line).Groups[1].Value;
                await writer.WriteAsync("250 OK\r\n");
            }
            else if (verb == "RCPT")
            {
                to.Add(Angle().Match(line).Groups[1].Value);
                await writer.WriteAsync("250 OK\r\n");
            }
            else if (verb == "DATA")
            {
                inData = true;
                await writer.WriteAsync("354 go ahead\r\n");
            }
            else if (verb == "QUIT")
            {
                await writer.WriteAsync("221 bye\r\n");
                return;
            }
            else await writer.WriteAsync("250 OK\r\n");
        }
    }

    /// <summary>multipart なら最初の text/plain パート、そうでなければ全体の本文を base64 から戻す</summary>
    static string BodyText(string raw)
    {
        var boundary = Boundary().Match(raw);
        var part = boundary.Success
            ? raw.Split($"--{boundary.Groups[1].Value}").FirstOrDefault(p => PlainPart().IsMatch(p))
            : raw;
        if (part is null) return "";
        var start = part.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var body = start < 0 ? "" : part[(start + 4)..];
        return Base64Part().IsMatch(part)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(Whitespace().Replace(body, "")))
            : body;
    }

    /// <summary>=?UTF-8?B?…?= の語を (折り返しも) 戻す</summary>
    static string DecodeWord(string s) =>
        string.Concat(Fold().Split(s).Select(w =>
            EncodedWord().Match(w) is { Success: true } m ? Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[1].Value)) : w));

    [GeneratedRegex("<([^>]*)>")]
    private static partial Regex Angle();

    // .NET の . は \r にも合うので、行の中身は [^\r\n] で書く
    [GeneratedRegex("^Subject: ([^\r\n]*(?:\r\n\\s[^\r\n]*)*)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex SubjectLine();

    [GeneratedRegex("boundary=\"?([^\"\r\n;]+)\"?", RegexOptions.IgnoreCase)]
    private static partial Regex Boundary();

    [GeneratedRegex("content-type: text/plain", RegexOptions.IgnoreCase)]
    private static partial Regex PlainPart();

    [GeneratedRegex("content-transfer-encoding: base64", RegexOptions.IgnoreCase)]
    private static partial Regex Base64Part();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex("\r\n\\s")]
    private static partial Regex Fold();

    [GeneratedRegex(@"^=\?UTF-8\?B\?(.*)\?=$")]
    private static partial Regex EncodedWord();
}

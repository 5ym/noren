using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.Validators;
using Noren.Data;
using Noren.Endpoints;

namespace Noren.Services;

/// <summary>
/// 今ログインしている店の管理者・スタッフ (docs/saas.md の「PR 10a」)。門番・/logout・画面の名前はここから読む。
/// single は今の OIDC_* のロールと店の DB の控え、saas は control の控えと店ごとの member
/// </summary>
public interface IMembership
{
    /// <summary>管理画面とスタッフ画面を開けるか (ログインの手段が設定されている)</summary>
    bool Enabled { get; }

    /// <summary>saas のログインの画面に出す IdP (AdminLogin.Google・AdminLogin.Microsoft のうち設定のあるもの)。single は空</summary>
    IReadOnlyList<string> Providers { get; }

    /// <summary>今の店でログインしている人。役は admin か staff</summary>
    Session? Current(HttpContext http);

    void SignOut(HttpContext http);
}

/// <summary>single: 今のまま (OIDC_* の IdP のロールと、店の DB の控え)</summary>
public sealed class SingleMembership(OidcConfig config) : IMembership
{
    public bool Enabled => config.Enabled;

    public IReadOnlyList<string> Providers => [];

    public Session? Current(HttpContext http) => http.RequestServices.GetRequiredService<Sessions>().Find(http.ReadCookie(Sessions.Cookie));

    public void SignOut(HttpContext http)
    {
        http.RequestServices.GetRequiredService<Sessions>().Destroy(http.ReadCookie(Sessions.Cookie));
        http.DeleteCookie(Sessions.Cookie);
    }
}

/// <summary>saas: control の控えを今の店で引き、役は毎回 member から</summary>
public sealed class SaasMembership(Admins admins, IReadOnlyList<string> providers) : IMembership
{
    public bool Enabled => providers.Count > 0;

    public IReadOnlyList<string> Providers => providers;

    public Session? Current(HttpContext http) => admins.Find(http.ReadCookie(Sessions.Cookie), ShopContext.Of(http)!.Id);

    public void SignOut(HttpContext http)
    {
        admins.Destroy(http.ReadCookie(Sessions.Cookie));
        http.DeleteCookie(Sessions.Cookie);
    }
}

/// <summary>
/// saas の管理者の IdP の 1 つ (Google か Microsoft)。&lt;NAME&gt;_CLIENT_ID と &lt;NAME&gt;_CLIENT_SECRET がそろえば開く。
/// &lt;NAME&gt;_ISSUER は偽の IdP のためだけ (既定は本物)
/// </summary>
public sealed record AdminIdp(string Provider, string Issuer, string ClientId, string ClientSecret)
{
    public const string GoogleIssuer = "https://accounts.google.com";

    /// <summary>Entra ID の common (職場・学校のアカウントと個人の Microsoft アカウント)。discovery の issuer は {tenantid} の形</summary>
    public const string MicrosoftIssuer = "https://login.microsoftonline.com/common/v2.0";

    public static AdminIdp? Google(Func<string, string?> env, SaasConfig saas) => From(env, saas, AdminLogin.Google, "GOOGLE", GoogleIssuer);

    public static AdminIdp? Microsoft(Func<string, string?> env, SaasConfig saas) => From(env, saas, AdminLogin.Microsoft, "MICROSOFT", MicrosoftIssuer);

    /// <summary>
    /// 人の鍵は発行元を含まないので、偽の発行元が本番に残ると好きな鍵で既にいる人になれる。
    /// 既定でない発行元は、SAAS_BASE_DOMAIN が localhost (手元と e2e) のときだけ受ける
    /// </summary>
    static AdminIdp? From(Func<string, string?> env, SaasConfig saas, string provider, string prefix, string defaultIssuer)
    {
        if (env($"{prefix}_CLIENT_ID") is not { Length: > 0 } id || env($"{prefix}_CLIENT_SECRET") is not { Length: > 0 } secret) return null;
        var issuer = (env($"{prefix}_ISSUER") ?? defaultIssuer).TrimEnd('/');
        if (issuer != defaultIssuer && saas.Scheme != "http")
            throw new InvalidOperationException($"{prefix}_ISSUER を替えられるのは SAAS_BASE_DOMAIN が localhost のときだけです (偽の IdP のため)");
        return new(provider, issuer, id, secret);
    }
}

/// <summary>
/// saas の管理者のログインの窓口 (docs/saas.md の「PR 10a」「PR 10b」)。
/// 店は bind のクッキーを付けて auth.&lt;SAAS_BASE_DOMAIN&gt; へ送り、auth は IdP で確かめて 60 秒・1 回きりの引換券を作り、
/// control から組んだ店の正式な origin へ送る。店はクッキーのハッシュが券と合うときだけ控えを作る
/// </summary>
public static partial class AdminLogin
{
    /// <summary>IdP の名前。admin_user.provider とスキームと戻りのパスに使う</summary>
    public const string Google = "google";

    public const string Microsoft = "microsoft";

    /// <summary>auth の Host だけが受ける IdP の戻り。店の Host では 404</summary>
    public const string CallbackRoot = "/oidc";

    public static string CallbackPath(string provider) => $"{CallbackRoot}/{provider}";

    /// <summary>店のブラウザに結ぶクッキー (30 分。管理者と買う人で 1 つ)。値は 256 ビットの乱数で、auth にはハッシュだけを渡す</summary>
    public const string HandoffCookie = "noren_handoff";

    static readonly TimeSpan HandoffTtl = TimeSpan.FromMinutes(30);

    /// <summary>
    /// ログインを始めるときの bind のクッキーを付け、そのハッシュを返す。生きているものがあれば値を替えずに期限だけ延ばす
    /// (ログインを押し直しても、待っているコードが外れないため。1 回きりは券が守る。docs/saas.md の「PR 11a」)
    /// </summary>
    public static string Handoff(HttpContext http)
    {
        var value = http.ReadCookie(HandoffCookie) is { Length: > 0 } live ? live : Rand.Token();
        http.SetCookie(HandoffCookie, value, HandoffTtl);
        return Sessions.Hash(value);
    }

    /// <summary>SHA-256 の base64url (Sessions.Hash の形)</summary>
    [GeneratedRegex(@"^[A-Za-z0-9_-]{43}\z")]
    internal static partial Regex BindShape();

    /// <summary>
    /// ボタンの provider。無ければ Google (provider を送らない前の版の画面のボタン)。設定の無い・知らない値は null
    /// </summary>
    static string? Provider(IMembership membership, string? given)
    {
        var p = string.IsNullOrEmpty(given) ? Google : given;
        return membership.Providers.Contains(p) ? p : null;
    }

    public static IServiceCollection AddAdminLogin(this IServiceCollection services, SaasConfig? saas, OidcConfig single, params AdminIdp?[] idps)
    {
        if (saas is null)
        {
            services.AddSingleton<IMembership>(new SingleMembership(single));
            return services;
        }
        var enabled = idps.OfType<AdminIdp>().ToList();
        services.AddSingleton(sp => ((Shops)sp.GetRequiredService<IShopResolver>()).Admins);
        services.AddSingleton<IMembership>(sp => new SaasMembership(sp.GetRequiredService<Admins>(), [.. enabled.Select(i => i.Provider)]));
        var auth = services.AddAuthentication();
        foreach (var idp in enabled)
        {
            auth.AddOpenIdConnect(idp.Provider, o =>
            {
                // Google は招待のアドレスを照らすのに email も読む (docs/saas.md の「PR 12a」。人の鍵は sub のまま)
                Configure(o, idp, saas, idp.Provider == Google ? "openid profile email" : "openid profile", CallbackPath(idp.Provider));
                o.Events.OnTokenValidated = ctx =>
                {
                    if (!Oidc.Signed(ctx))
                    {
                        ctx.Fail("署名の無い ID トークンは受けません");
                        return Task.CompletedTask;
                    }
                    var payload = JsonNode.Parse(Base64UrlEncoder.Decode(ctx.SecurityToken.RawPayload));
                    var subject = Subject(idp.Provider, payload);
                    var items = ctx.Properties?.Items;
                    var sp = ctx.HttpContext.RequestServices;
                    // プラットフォームの管理者のログイン (docs/saas.md の「PR 12b」)。店を持たない券を app. へ送る。PLATFORM_ADMINS は app. が券を使うときに見る
                    if (subject is not null && items is not null && items.TryGetValue("platform", out var platform) && platform == "1"
                        && items.TryGetValue("bind", out var platformBind) && platformBind is not null)
                    {
                        var platformUser = sp.GetRequiredService<Admins>().SignedIn(idp.Provider, subject, Str(payload, "name") ?? "");
                        var platformTicket = ((Shops)sp.GetRequiredService<IShopResolver>()).Platform.IssueTicket(platformBind, platformUser);
                        ctx.HttpContext.Response.Redirect($"{saas.AppOrigin}/login/complete?t={platformTicket}");
                        ctx.HandleResponse();
                        return Task.CompletedTask;
                    }
                    if (subject is null || items is null || !items.TryGetValue("shop", out var shopId) || !items.TryGetValue("bind", out var bind) || shopId is null || bind is null)
                    {
                        ctx.Fail("人の鍵か state の店がありません");
                        return Task.CompletedTask;
                    }
                    // 券を送る先は state の店の、control の slug から組んだ正式な origin だけ (to や Host からは組まない)
                    if (sp.GetRequiredService<IShopResolver>() is not Shops shops || shops.OriginOf(shopId) is not { } origin)
                    {
                        ctx.Fail("店が見つかりません");
                        return Task.CompletedTask;
                    }
                    var admins = sp.GetRequiredService<Admins>();
                    var userId = admins.SignedIn(idp.Provider, subject, Str(payload, "name") ?? "");
                    // 招待から来たログインは、招待と、IdP がそのアドレスを今も持つと言えるときのアドレスを券に載せる。受けるのは店の /login/complete
                    var invite = items.TryGetValue("invite", out var i) ? i : null;
                    var ticket = admins.IssueTicket(shopId, bind, userId, invite, invite is null ? null : BuyerAuth.LinkableEmail(idp.Provider, payload));
                    var to = Oidc.SafeReturn(items.TryGetValue("to", out var t) ? t : null);
                    ctx.HttpContext.Response.Redirect($"{origin}/login/complete?t={ticket}&to={Uri.EscapeDataString(to)}");
                    // ここで止める。auth には控えを作らない
                    ctx.HandleResponse();
                    return Task.CompletedTask;
                };
                o.Events.OnRemoteFailure = async ctx =>
                {
                    ctx.HttpContext.RequestServices.GetRequiredService<ILogger<Admins>>().LogWarning("店の管理者のログインを断りました: {Reason}", ctx.Failure?.Message ?? "不明な理由");
                    ctx.HandleResponse();
                    await Text(ctx.HttpContext, 403, "ログインできませんでした。店のログインの画面からやり直してください");
                };
            });
        }
        return services;
    }

    /// <summary>
    /// auth. の IdP のハンドラの組み立て (管理者と買う人で同じ。docs/saas.md の「PR 10a」「PR 10b」「PR 11b」)。
    /// プロトコルと署名・発行元の確かめ方・毎回アカウントを選ばせる・__Host- のクッキー・戻り先を設定から組む。誰を通すか (Events.OnTokenValidated) は呼ぶ側
    /// </summary>
    internal static void Configure(OpenIdConnectOptions o, AdminIdp idp, SaasConfig saas, string scope, string callbackPath)
    {
        Oidc.Protocol(o, idp.Issuer, idp.ClientId, idp.ClientSecret, scope, callbackPath);
        // 会場の共用の端末のため、毎回アカウントを選ばせる (前の人の IdP のセッションで入らない)
        o.Prompt = "select_account";
        if (idp.Provider == Google)
        {
            // Google の ID トークンの iss は https の無い書き方のこともある
            if (idp.Issuer == AdminIdp.GoogleIssuer) o.TokenValidationParameters.ValidIssuers = [AdminIdp.GoogleIssuer, "accounts.google.com"];
        }
        else
        {
            Common(o, idp.Issuer);
        }
        // auth の Host のクッキー。兄弟の店から上書きされないよう __Host- で、要求が http でも Secure
        o.CorrelationCookie.Name = "__Host-noren_corr.";
        o.NonceCookie.Name = "__Host-noren_nonce.";
        foreach (var cookie in new[] { o.CorrelationCookie, o.NonceCookie })
        {
            cookie.Path = "/";
            cookie.SecurePolicy = CookieSecurePolicy.Always;
        }
        // 戻り先は設定から組む (Host から組まない)。コードの引き換えのときもこの値を使う
        o.Events.OnRedirectToIdentityProvider = ctx =>
        {
            ctx.ProtocolMessage.RedirectUri = saas.AuthOrigin + callbackPath;
            return Task.CompletedTask;
        };
    }

    /// <summary>
    /// Entra ID の common (docs/saas.md の「PR 10b」)。discovery の issuer は https://login.microsoftonline.com/{tenantid}/v2.0 で、
    /// iss はテナントごとに違う。AadIssuerValidator がトークンの tid を埋めた issuer と iss を比べる。
    /// discovery はハンドラと同じ 1 つのマネージャから読む (provider はいつもそれを返す。v1 の sts.windows.net 用の別のマネージャを作らせない)
    /// </summary>
    static void Common(OpenIdConnectOptions o, string issuer)
    {
        var metadata = new ConfigurationManager<OpenIdConnectConfiguration>(
            issuer + "/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever { RequireHttps = o.RequireHttpsMetadata });
        o.ConfigurationManager = metadata;
        o.TokenValidationParameters.IssuerValidator = AadIssuerValidator.GetAadIssuerValidator(issuer, null, _ => metadata).Validate;
        // jwks の鍵に issuer があれば、トークンのテナントのものだけを受ける
        o.TokenValidationParameters.EnableAadSigningKeyIssuerValidation();
    }

    /// <summary>
    /// 人の鍵。Google は sub。Microsoft は &lt;tid&gt;:&lt;oid&gt; (sub はアプリの登録ごとに違う)。
    /// tid は ID トークンの中身から読む (無ければ AadIssuerValidator は iss から読むので、ここで断る)。アドレスは読まない
    /// </summary>
    internal static string? Subject(string provider, JsonNode? payload)
    {
        if (provider == Google) return Str(payload, "sub") is { Length: > 0 } sub ? sub : null;
        return Str(payload, "tid") is { Length: > 0 } tid && Str(payload, "oid") is { Length: > 0 } oid ? $"{tid}:{oid}" : null;
    }

    static string? Str(JsonNode? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    static Task Text(HttpContext http, int status, string body)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/plain; charset=utf-8";
        return http.Response.WriteAsync(body);
    }

    /// <summary>
    /// auth の Host の要求を、店の入口 (UseShop) より前の別の枝で扱う。/start と IdP の戻りのほかは 404。
    /// 店の Host の /oidc/* は 404 (IdP の戻りは auth でだけ受ける)
    /// </summary>
    public static void UseAuthHost(this WebApplication app, SaasConfig saas)
    {
        // /api/health は Host に依らず入口 (UseShop) が答える
        app.MapWhen(http => string.Equals(http.Request.Host.Value, saas.AuthHost, StringComparison.OrdinalIgnoreCase)
            && !http.Request.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase), auth =>
        {
            // auth のクッキーも店と同じく __Host- と Secure (Guard.CookieName・CookieOptions がこの印を見る)
            // 買う人の窓口 (docs/saas.md の「PR 11a」) は IdP のハンドラを使わないので、認証より前で受ける
            auth.Use((http, next) =>
            {
                Guard.MarkSaas(http);
                return BuyerAuth.Owns(http.Request.Path) ? BuyerAuth.Handle(http, saas) : next(http);
            });
            // IdP の戻り (/oidc/<provider>) はハンドラが受ける
            auth.UseAuthentication();
            auth.Run(async http =>
            {
                var membership = http.RequestServices.GetRequiredService<IMembership>();
                if (!http.Request.Path.Equals("/start", StringComparison.OrdinalIgnoreCase) || !HttpMethods.IsGet(http.Request.Method) || !membership.Enabled)
                {
                    await Text(http, 404, "Not Found");
                    return;
                }
                var q = http.Request.Query;
                var shopId = q["shop"].ToString();
                var bind = q["bind"].ToString();
                var invite = q["invite"].FirstOrDefault();
                // プラットフォームの管理者のログイン (docs/saas.md の「PR 12b」)。店を見ない
                if (q["platform"] == "1")
                {
                    if (Provider(membership, q["provider"].FirstOrDefault()) is not { } p || !BindShape().IsMatch(bind)
                        || !((Shops)http.RequestServices.GetRequiredService<IShopResolver>()).Platform.Enabled)
                    {
                        await Text(http, 400, "ログインを始められません。管理の画面からやり直してください");
                        return;
                    }
                    var platform = new AuthenticationProperties();
                    platform.Items["platform"] = "1";
                    platform.Items["bind"] = bind;
                    await http.ChallengeAsync(p, platform);
                    return;
                }
                if (Provider(membership, q["provider"].FirstOrDefault()) is not { } provider || !BindShape().IsMatch(bind)
                    || ((Shops)http.RequestServices.GetRequiredService<IShopResolver>()).OriginOf(shopId) is null
                    || (!string.IsNullOrEmpty(invite) && http.RequestServices.GetRequiredService<Admins>().LiveInvite(invite, shopId) is null))
                {
                    await Text(http, 400, "ログインを始められません。店のログインの画面からやり直してください");
                    return;
                }
                var props = new AuthenticationProperties();
                // 招待は生きているものだけ。state にはハッシュを入れる (docs/saas.md の「PR 12a」)
                if (!string.IsNullOrEmpty(invite)) props.Items["invite"] = Sessions.Hash(invite);
                props.Items["shop"] = shopId;
                props.Items["bind"] = bind;
                props.Items["to"] = Oidc.SafeReturn(q["to"].FirstOrDefault());
                await http.ChallengeAsync(provider, props);
            });
        });
        app.Use((http, next) =>
            http.Request.Path.StartsWithSegments(CallbackRoot, StringComparison.OrdinalIgnoreCase) ? Text(http, 404, "Not Found") : next(http));
    }

    /// <summary>店の Host の口: ログインを始める (POST /login/start) と、引換券を受ける (GET /login/complete)</summary>
    public static void MapAdminLogin(this WebApplication app, SaasConfig saas)
    {
        // ログインを始める (POST /login/start) と、招待を受けるログインを始める (POST /invite/start。docs/saas.md の「PR 12a」)
        async Task<IResult> Start(HttpContext http, ShopContext shop, IMembership membership, bool invite)
        {
            if (!membership.Enabled) return Results.NotFound();
            var form = await http.Request.ReadFormAsync();
            var t = form["t"].FirstOrDefault();
            if (Provider(membership, form["provider"].FirstOrDefault()) is not { } provider || (invite && string.IsNullOrEmpty(t)))
                return Results.Text("ログインを始められません。ログインの画面からやり直してください", "text/plain; charset=utf-8", statusCode: 400);
            var bind = Handoff(http);
            var to = invite ? "/" : Oidc.SafeReturn(form["to"].FirstOrDefault());
            var extra = invite ? $"&invite={Uri.EscapeDataString(t!)}" : "";
            // POST のあとの移動は 303 (GET で auth へ)
            http.Response.Headers.Location = $"{saas.AuthOrigin}/start?provider={provider}&shop={shop.Id}&bind={bind}&to={Uri.EscapeDataString(to)}{extra}";
            return Results.StatusCode(StatusCodes.Status303SeeOther);
        }
        app.MapPost("/login/start", (HttpContext http, ShopContext shop, IMembership membership) => Start(http, shop, membership, false)).DisableAntiforgery();
        app.MapPost("/invite/start", (HttpContext http, ShopContext shop, IMembership membership) => Start(http, shop, membership, true)).DisableAntiforgery();

        app.MapGet("/login/complete", (HttpContext http, ShopContext shop, Admins admins) =>
        {
            var bind = http.ReadCookie(HandoffCookie);
            http.DeleteCookie(HandoffCookie);
            http.Response.Headers.CacheControl = "no-store";
            if (admins.RedeemTicket(http.Request.Query["t"].FirstOrDefault(), shop.Id, bind) is not { } ticket)
                return Results.Text("ログインをやり直してください", "text/plain; charset=utf-8", statusCode: 403);
            // 招待を受けるのと控えを作るのは 1 つのトランザクション (受けるのは券と bind が通ってから)
            var entry = admins.Enter(shop.Id, ticket);
            if (entry.InviteRefused)
                return Results.Text("この招待は使えません", "text/plain; charset=utf-8", statusCode: 403);
            if (entry.Code is { } code)
                return Results.Text($"招待を受けました。owner が承認するとログインできます。照合の番号: {code}", "text/plain; charset=utf-8", statusCode: 403);
            if (entry.Token is not { } token)
                return Results.Text("この店のメンバーではありません", "text/plain; charset=utf-8", statusCode: 403);
            // 前の控えが残っていれば消す (同じ端末で人を替えてログインし直したとき。メンバーでない人のログインでは消さない)
            admins.Destroy(http.ReadCookie(Sessions.Cookie));
            http.SetCookie(Sessions.Cookie, token, Admins.SessionTtl);
            var to = Oidc.SafeReturn(http.Request.Query["to"].FirstOrDefault());
            if (to == "/") to = admins.Find(token, shop.Id)?.Role == "admin" ? "/admin" : "/staff";
            return Results.Redirect(to);
        });
    }
}

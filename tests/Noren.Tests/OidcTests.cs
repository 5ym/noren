using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Noren.Data;
using Noren.Endpoints;
using Noren.Services;

namespace Noren.Tests;

/// <summary>誰を通すか (ロール) と、戻り先の決め方。IdP は使わない</summary>
[TestClass]
public class OidcRoleTests
{
    static OidcConfig Config(string adminRole = "admin", string staffRole = "staff", string roleClaim = "") => new()
    {
        Issuer = "https://login.example",
        ClientId = "c",
        ClientSecret = "s",
        AdminRole = adminRole,
        StaffRole = staffRole,
        RoleClaim = roleClaim,
    };

    static Claims C(IReadOnlyList<string>? roles = null, IReadOnlyList<string>? groups = null, bool overflow = false) => new()
    {
        Sub = "user-1",
        Roles = roles,
        Groups = groups,
        GroupsOverflow = overflow,
    };

    [TestMethod]
    public void 管理者のロールならadminでスタッフのロールだけならstaff_groupsでもよい()
    {
        var config = Config();
        Assert.AreEqual("admin", Oidc.Allowed(config, C(roles: ["admin"])).Role);
        Assert.AreEqual("admin", Oidc.Allowed(config, C(groups: ["admin", "staff"])).Role);
        Assert.AreEqual("staff", Oidc.Allowed(config, C(roles: ["staff"])).Role);
        Assert.IsNull(Oidc.Allowed(config, C(roles: ["reader"])).Role);
        Assert.IsNull(Oidc.Allowed(config, C()).Role);
        Assert.Contains("多すぎ", Oidc.Allowed(config, C(overflow: true)).Reason!);

        // ロールの値は差し替えられる
        var custom = Config(adminRole: "boss", staffRole: "crew");
        Assert.IsNull(Oidc.Allowed(custom, C(roles: ["admin"])).Role);
        Assert.AreEqual("staff", Oidc.Allowed(custom, C(roles: ["crew"])).Role);
        Assert.AreEqual("admin", Oidc.Allowed(custom, C(roles: ["boss"])).Role);
    }

    [TestMethod]
    public void OIDC_ROLE_CLAIMで入れ子のclaimからロールを読む()
    {
        var nested = Config(roleClaim: "realm_access.roles");
        var claims = Oidc.ReadClaims(nested, """{"sub":"u","roles":["admin"],"realm_access":{"roles":["staff"]}}""");
        Assert.AreSequenceEqual(["staff"], claims.Custom!, SequenceOrder.InAnyOrder);
        // 指定したら roles / groups は見ない
        Assert.AreEqual("staff", Oidc.Allowed(nested, claims).Role);

        var single = Config(roleClaim: "role");
        Assert.AreEqual("admin", Oidc.Allowed(single, Oidc.ReadClaims(single, """{"sub":"u","role":"admin"}""")).Role);

        var plain = Oidc.ReadClaims(Config(), """{"sub":"u","name":"テスト 太郎","groups":["staff"],"_claim_names":{"groups":"src1"}}""");
        Assert.AreEqual("テスト 太郎", plain.DisplayName);
        Assert.AreSequenceEqual(["staff"], plain.Groups!, SequenceOrder.InAnyOrder);
        Assert.IsTrue(plain.GroupsOverflow);
    }

    [TestMethod]
    public void 戻り先は自分のところの絶対パスだけ()
    {
        Assert.AreEqual("/", Oidc.SafeReturn(null));
        Assert.AreEqual("/", Oidc.SafeReturn("//evil.example"));
        Assert.AreEqual("/", Oidc.SafeReturn("/\\evil.example"));
        Assert.AreEqual("/", Oidc.SafeReturn("https://evil.example"));
        // ブラウザは URL のタブと改行を取り除くので、/<TAB>/evil は //evil になる
        Assert.AreEqual("/", Oidc.SafeReturn("/\t/evil.example"));
        Assert.AreEqual("/", Oidc.SafeReturn("/\n/evil.example"));
        Assert.AreEqual("/", Oidc.SafeReturn("/a\\b"));
        Assert.AreEqual("/admin/x", Oidc.SafeReturn("/admin/x"));
        // ASCII でない文字は %XX に (Location のヘッダに書けるように)。4 バイトの文字も
        Assert.AreEqual("/admin/x?q=%E6%97%A5%E6%9C%AC", Oidc.SafeReturn("/admin/x?q=日本"));
        Assert.AreEqual("/%E3%81%82/%F0%9F%98%80", Oidc.SafeReturn("/あ/😀"));
    }
}

/// <summary>
/// ログインの流れを通しで確かめる。偽の IdP とアプリをどちらも 127.0.0.1 の空きポートで上げ、
/// リダイレクトを手で追う (/login → IdP の authorize → /login/callback)。
/// 偽の IdP は ID トークンの中身や署名をテストごとに崩せる。
/// </summary>
[TestClass]
public class OidcLoginTests
{
    internal const string ClientId = "noren-test";
    internal const string ClientSecret = "shhh";

    /// <summary>
    /// 偽の IdP。discovery・authorize・token・jwks の 4 つ。
    /// microsoft にすると Entra ID の common の形 (Issuer は .../ms/common/v2.0、discovery の issuer は {tenantid} の形、
    /// トークンに tid と oid、jwks の鍵に issuer)
    /// </summary>
    internal sealed class FakeIdp : IAsyncDisposable
    {
        /// <summary>偽の Microsoft のテナントと人の既定</summary>
        public const string Tid = "11111111-1111-1111-1111-111111111111";
        public const string Oid = "22222222-2222-2222-2222-222222222222";

        readonly WebApplication app;
        public RSA Key { get; } = RSA.Create(2048);
        /// <summary>設定に入れる発行元 (Microsoft は authority の .../common/v2.0)</summary>
        public string Issuer { get; private set; } = "";
        string Origin => app.Urls.First();
        /// <summary>Microsoft の discovery と jwks の鍵の issuer ({tenantid} の形)</summary>
        public string TenantTemplate => $"{Origin}/ms/{{tenantid}}/v2.0";
        /// <summary>Microsoft の jwks の鍵の issuer (別のテナントの鍵、を試す)。null なら TenantTemplate</summary>
        public string? KeyIssuer { get; set; }
        /// <summary>ID トークンの中身をいじる (発行元・宛先・期限・nonce・ロール)</summary>
        public Action<Dictionary<string, object>> Claims { get; set; } = _ => { };
        /// <summary>組み上がった ID トークンをいじる (署名を崩す・alg を替える)</summary>
        public Func<string, string> Token { get; set; } = t => t;
        /// <summary>署名に使う鍵 (jwks に載せない鍵で署名する、を試す)</summary>
        public RSA? SignWith { get; set; }
        public string Alg { get; set; } = "RS256";
        /// <summary>トークンの引き換えで受け取った code_verifier が、認可のときの challenge に合ったか</summary>
        public bool? PkceMatched { get; private set; }
        public string? RedirectUri { get; private set; }
        /// <summary>認可の要求の prompt</summary>
        public string? Prompt { get; private set; }
        readonly ConcurrentDictionary<string, (string Nonce, string Challenge)> codes = new();

        static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        /// <summary>Microsoft の、そのテナントの発行元</summary>
        public string TenantIssuer(string tid) => $"{Origin}/ms/{tid}/v2.0";

        FakeIdp(bool microsoft)
        {
            var root = microsoft ? "/ms/common/v2.0" : "/idp";
            var b = WebApplication.CreateSlimBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            app = b.Build();
            app.MapGet($"{root}/.well-known/openid-configuration", () => Results.Json(new Dictionary<string, string>
            {
                ["issuer"] = microsoft ? TenantTemplate : Issuer,
                ["authorization_endpoint"] = $"{Issuer}/authorize",
                ["token_endpoint"] = $"{Issuer}/token",
                ["jwks_uri"] = $"{Issuer}/keys",
            }));
            app.MapGet($"{root}/keys", () =>
            {
                var p = Key.ExportParameters(false);
                var key = new Dictionary<string, string> { ["kty"] = "RSA", ["kid"] = "k1", ["use"] = "sig", ["alg"] = "RS256", ["n"] = B64(p.Modulus!), ["e"] = B64(p.Exponent!) };
                if (microsoft) key["issuer"] = KeyIssuer ?? TenantTemplate;
                return Results.Json(new { keys = new[] { key } });
            });
            app.MapGet($"{root}/authorize", (HttpContext http) =>
            {
                var q = http.Request.Query;
                RedirectUri = q["redirect_uri"];
                Prompt = q["prompt"];
                if (q["code_challenge_method"] != "S256" || q["response_type"] != "code") return Results.BadRequest("PKCE (S256) の認可コードフローではない");
                var code = Guid.NewGuid().ToString("N");
                codes[code] = (q["nonce"].ToString(), q["code_challenge"].ToString());
                return Results.Redirect($"{q["redirect_uri"]}?code={code}&state={Uri.EscapeDataString(q["state"].ToString())}");
            });
            app.MapPost($"{root}/token", async (HttpContext http) =>
            {
                var form = await http.Request.ReadFormAsync();
                if (!codes.TryRemove(form["code"].ToString(), out var login) || form["client_secret"] != ClientSecret || form["client_id"] != ClientId)
                    return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                PkceMatched = B64(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))) == login.Challenge;
                if (PkceMatched != true) return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var claims = new Dictionary<string, object>
                {
                    ["iss"] = microsoft ? TenantIssuer(Tid) : Issuer,
                    ["aud"] = ClientId,
                    ["sub"] = "user-1",
                    ["name"] = "テスト 太郎",
                    ["nonce"] = login.Nonce,
                    ["iat"] = now,
                    ["exp"] = now + 3600,
                    ["roles"] = new[] { "admin" },
                };
                if (microsoft)
                {
                    claims["tid"] = Tid;
                    claims["oid"] = Oid;
                    claims["ver"] = "2.0";
                }
                Claims(claims);
                return Results.Json(new { access_token = "at", token_type = "Bearer", id_token = Token(Sign(claims)) });
            });
        }

        string Sign(Dictionary<string, object> claims)
        {
            var head = B64(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> { ["alg"] = Alg, ["kid"] = "k1", ["typ"] = "JWT" }));
            var body = B64(JsonSerializer.SerializeToUtf8Bytes(claims));
            var sig = (SignWith ?? Key).SignData(Encoding.ASCII.GetBytes($"{head}.{body}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return $"{head}.{body}.{B64(sig)}";
        }

        public static async Task<FakeIdp> Start(bool microsoft = false)
        {
            var idp = new FakeIdp(microsoft);
            await idp.app.StartAsync();
            idp.Issuer = idp.Origin + (microsoft ? "/ms/common/v2.0" : "/idp");
            return idp;
        }

        public async ValueTask DisposeAsync()
        {
            await app.DisposeAsync();
            Key.Dispose();
        }
    }

    /// <summary>アプリの認証まわりだけを上げたもの (Program.cs と同じ登録)</summary>
    sealed class Shop : IAsyncDisposable
    {
        public required FakeIdp Idp { get; init; }
        public required WebApplication App { get; init; }
        public required Fixture F { get; init; }
        public required HttpClient Client { get; init; }
        public string Url => App.Urls.First();

        public static async Task<Shop> Start()
        {
            var idp = await FakeIdp.Start();
            var f = new Fixture();
            var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            // アプリと同じく、店のデータは今の店 (SingleShop) からリクエストごとに作る
            b.Host.UseDefaultServiceProvider(o => { o.ValidateScopes = true; o.ValidateOnBuild = true; });
            b.Services.AddNorenShop(new SingleShop(f.Db, Path.Combine(f.Dir, "products")));
            var config = new OidcConfig { Issuer = idp.Issuer, ClientId = ClientId, ClientSecret = ClientSecret };
            b.Services.AddNorenOidc(config);
            b.Services.AddAdminLogin(null, config);
            var app = b.Build();
            app.UseShop();
            app.UseAuthentication();
            app.UseAuthGate();
            app.MapAuth(null);
            app.MapGet("/admin", () => "admin page");
            app.MapGet("/staff/{**rest}", () => "staff page");
            await app.StartAsync();
            var handler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() };
            return new Shop { Idp = idp, App = app, F = f, Client = new HttpClient(handler) };
        }

        /// <summary>/login から IdP を回って callback の応答まで</summary>
        public async Task<HttpResponseMessage> Login(string to = "")
        {
            using var start = await Client.GetAsync($"{Url}/login{(to == "" ? "" : $"?to={Uri.EscapeDataString(to)}")}");
            Assert.AreEqual(HttpStatusCode.Redirect, start.StatusCode);
            Assert.StartsWith($"{Idp.Issuer}/authorize?", start.Headers.Location!.ToString());
            using var authorize = await Client.GetAsync(start.Headers.Location);
            Assert.AreEqual(HttpStatusCode.Redirect, authorize.StatusCode);
            return await Client.GetAsync(authorize.Headers.Location);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
            await Idp.DisposeAsync();
            F.Dispose();
        }
    }

    [TestMethod]
    public async Task 正しいログインは控えを作りロールの画面へ送る()
    {
        await using var s = await Shop.Start();
        using var res = await s.Login();
        Assert.AreEqual(HttpStatusCode.Redirect, res.StatusCode);
        Assert.AreEqual("/admin", res.Headers.Location!.ToString());
        // PKCE の verifier が challenge に合い、戻り先は /login/callback
        Assert.IsTrue(s.Idp.PkceMatched == true);
        Assert.AreEqual($"{s.Url}/login/callback", s.Idp.RedirectUri);
        var cookie = res.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith($"{Sessions.Cookie}=", StringComparison.Ordinal));
        var id = cookie[(Sessions.Cookie.Length + 1)..cookie.IndexOf(';', StringComparison.Ordinal)];
        var session = new Sessions(s.F.Db).Find(id);
        Assert.AreEqual("admin", session?.Role);
        Assert.AreEqual("テスト 太郎", session?.Name);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        // ログインしたので管理画面が開く
        using var admin = await s.Client.GetAsync($"{s.Url}/admin");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
    }

    [TestMethod]
    public async Task スタッフは頼んだ戻り先へ_外への戻り先は使わない()
    {
        await using var s = await Shop.Start();
        s.Idp.Claims = c => c["roles"] = new[] { "staff" };
        using var res = await s.Login("/staff/o/ABC");
        Assert.AreEqual("/staff/o/ABC", res.Headers.Location!.ToString());
        using var evil = await s.Login("//evil.example/x");
        Assert.AreEqual("/staff", evil.Headers.Location!.ToString());
        // スタッフに管理画面は開けない
        using var admin = await s.Client.GetAsync($"{s.Url}/admin");
        Assert.AreEqual(HttpStatusCode.Forbidden, admin.StatusCode);
    }

    /// <summary>断られたときは 403 で理由を出し、ログインの控えは作らない</summary>
    static async Task<string> Refused(Shop s)
    {
        using var res = await s.Login();
        var body = await res.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.StartsWith("ログインできませんでした", body);
        Assert.IsFalse(res.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith($"{Sessions.Cookie}=", StringComparison.Ordinal)));
        using var c = s.F.Db.Open();
        Assert.AreEqual(0, c.ExecuteScalar<long>("SELECT COUNT(*) FROM login"));
        return body;
    }

    [TestMethod]
    public async Task 署名を崩したIDトークンは断る()
    {
        await using var s = await Shop.Start();
        // 中身を書き換えて署名はそのまま (ロールを staff から admin に上げる、を想定)
        s.Idp.Claims = c => c["roles"] = new[] { "staff" };
        s.Idp.Token = t =>
        {
            var parts = t.Split('.');
            var body = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Convert.FromBase64String(Pad(parts[1])))!;
            body["roles"] = JsonSerializer.SerializeToElement(new[] { "admin" });
            return $"{parts[0]}.{Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(body)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.{parts[2]}";
        };
        await Refused(s);
    }

    static string Pad(string b64url)
    {
        var s = b64url.Replace('-', '+').Replace('_', '/');
        return s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '=');
    }

    [TestMethod]
    public async Task jwksに無い鍵で署名したIDトークンは断る()
    {
        await using var s = await Shop.Start();
        using var other = RSA.Create(2048);
        s.Idp.SignWith = other;
        await Refused(s);
    }

    [TestMethod]
    public async Task 署名の無いIDトークン_algがnoneは断る()
    {
        await using var s = await Shop.Start();
        s.Idp.Alg = "none";
        s.Idp.Token = t => t[..(t.LastIndexOf('.') + 1)];
        await Refused(s);
    }

    [TestMethod]
    [DataRow("iss", "https://evil.example")]
    [DataRow("aud", "someone-else")]
    [DataRow("nonce", "replayed")]
    public async Task 発行元_宛先_nonceが違うIDトークンは断る(string claim, string value)
    {
        await using var s = await Shop.Start();
        s.Idp.Claims = c => c[claim] = value;
        await Refused(s);
    }

    [TestMethod]
    public async Task 期限の切れたIDトークンは断る()
    {
        await using var s = await Shop.Start();
        s.Idp.Claims = c =>
        {
            var past = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
            c["iat"] = past;
            c["exp"] = past + 600;
        };
        await Refused(s);
    }

    [TestMethod]
    public async Task ロールの無い人は理由を出して断る()
    {
        await using var s = await Shop.Start();
        s.Idp.Claims = c => c["roles"] = new[] { "reader" };
        Assert.Contains("持っていません", await Refused(s));
    }

    [TestMethod]
    public async Task 自分で始めていないcallbackは断る()
    {
        await using var s = await Shop.Start();
        // 相関のクッキー (state の控え) が無い callback。他人のブラウザに code を踏ませる攻撃の形
        using var res = await s.Client.GetAsync($"{s.Url}/login/callback?code=x&state=forged");
        Assert.AreEqual(HttpStatusCode.Forbidden, res.StatusCode);
        // IdP がエラーで戻したとき
        using var denied = await s.Client.GetAsync($"{s.Url}/login/callback?error=access_denied");
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [TestMethod]
    public async Task ログインし直すと前の控えは消える()
    {
        await using var s = await Shop.Start();
        using var first = await s.Login();
        Assert.AreEqual(HttpStatusCode.Redirect, first.StatusCode);
        s.Idp.Claims = c => c["roles"] = new[] { "staff" };
        using var second = await s.Login();
        Assert.AreEqual("/staff", second.Headers.Location!.ToString());
        using var c = s.F.Db.Open();
        Assert.AreEqual(1, c.ExecuteScalar<long>("SELECT COUNT(*) FROM login"));
        Assert.AreEqual("staff", c.ExecuteScalar<string>("SELECT role FROM login"));
    }

    [TestMethod]
    public async Task IdPのエラーの中身は画面に出さない()
    {
        await using var s = await Shop.Start();
        s.Idp.Claims = c => c["aud"] = "someone-else";
        var body = await Refused(s);
        Assert.DoesNotContain("IDX", body);
        Assert.DoesNotContain("someone-else", body);
    }

    [TestMethod]
    public void フォームのOriginはPUBLIC_URLと比べHostは見ない()
    {
        static DefaultHttpContext Request(string host, string? origin)
        {
            var http = new DefaultHttpContext();
            http.Request.Scheme = "https";
            http.Request.Host = new HostString(host);
            if (origin is not null) http.Request.Headers.Origin = origin;
            return http;
        }
        const string pub = "https://shop.example";
        Assert.IsTrue(AuthEndpoints.SameOrigin(Request("shop.example", "https://shop.example"), pub));
        // Host を偽っても、偽った Host の Origin は通らない
        Assert.IsFalse(AuthEndpoints.SameOrigin(Request("evil.example", "https://evil.example"), pub));
        Assert.IsFalse(AuthEndpoints.SameOrigin(Request("shop.example", "http://shop.example"), pub));
        // Origin の無い送信 (古いブラウザ・curl) は通す
        Assert.IsTrue(AuthEndpoints.SameOrigin(Request("shop.example", null), pub));
    }

    [TestMethod]
    public async Task 管理画面は大文字小文字を変えてもログインへ送る()
    {
        await using var s = await Shop.Start();
        foreach (var path in new[] { "/admin", "/ADMIN", "/Admin", "/STAFF/x" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{s.Url}{path}");
            req.Headers.Accept.ParseAdd("text/html");
            using var res = await s.Client.SendAsync(req);
            Assert.AreEqual(HttpStatusCode.Redirect, res.StatusCode);
            Assert.StartsWith("/login?to=", res.Headers.Location!.ToString());
        }
        using var api = await s.Client.PostAsync($"{s.Url}/ADMIN", null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, api.StatusCode);
    }
}

[TestClass]
public class SessionsTests
{
    [TestMethod]
    public void 作った控えは引けて消せば引けない()
    {
        using var f = new Fixture();
        var sessions = new Sessions(f.Db);
        var s = sessions.Create("user-1", "テスト 太郎", "staff");
        var found = sessions.Find(s.Id);
        Assert.AreEqual("user-1", found?.Subject);
        Assert.AreEqual("staff", found?.Role);
        Assert.IsNull(sessions.Find("nope"));
        Assert.IsNull(sessions.Find(null));
        sessions.Destroy(s.Id);
        Assert.IsNull(sessions.Find(s.Id));
    }

    [TestMethod]
    public void DBにはトークンをそのまま書かない()
    {
        using var f = new Fixture();
        var s = new Sessions(f.Db).Create("user-1", "テスト 太郎", "admin");
        using var c = f.Db.Open();
        Assert.AreEqual(0, c.ExecuteScalar<long>("SELECT COUNT(*) FROM login WHERE tokenHash = @t", Sql.Args(new { t = s.Id })));
        Assert.AreEqual(Sessions.Hash(s.Id), c.ExecuteScalar<string>("SELECT tokenHash FROM login"));
    }

    [TestMethod]
    public void 切れた控えは通らない()
    {
        using var f = new Fixture();
        var sessions = new Sessions(f.Db);
        var s = sessions.Create("user-1", "テスト 太郎", "admin");
        using (var c = f.Db.Open()) c.Execute("UPDATE login SET expiresAt = 1");
        Assert.IsNull(sessions.Find(s.Id));
    }
}

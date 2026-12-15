using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Noren.Data;
using Noren.Endpoints;
using Noren.Services;

namespace Noren.Tests;

/// <summary>saas の店の管理者のログイン (docs/saas.md の「PR 10a」)。引換券・控え・auth. の窓口</summary>
[TestClass]
public class AdminLoginTests
{
    const string Base = "shop.test";

    internal sealed class Platform : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "noren-tests", Guid.NewGuid().ToString("N"));
        public SaasConfig Config { get; }
        public Shops Shops { get; }
        public Admins Admins => Shops.Admins;
        public string A { get; }
        public string B { get; }

        public Platform(string? platformAdmins = null)
        {
            Directory.CreateDirectory(Dir);
            Config = new SaasConfig(Base, Path.Combine(Dir, "control.db"), Path.Combine(Dir, "shops"))
            {
                PlatformAdmins = Noren.Data.Platform.ParseAdmins(platformAdmins),
            };
            Shops = Shops.Open(Config, NullLogger<Shops>.Instance);
            A = Shops.Create("a");
            B = Shops.Create("b");
        }

        public long Scalar(string sql)
        {
            using var c = new Db(Config.ControlPath, Migrations.Control).Open();
            return c.ExecuteScalar<long>(sql);
        }

        public void Exec(string sql)
        {
            using var c = new Db(Config.ControlPath, Migrations.Control).Open();
            c.Execute(sql);
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Dir, recursive: true);
            }
            catch (IOException)
            {
                // 一時フォルダなので、消せなくても困らない
            }
        }
    }

    // ---- 引換券と控え (DB) ----

    [TestMethod]
    public void 券は1回きりで_合うbindと店のときだけ通る()
    {
        using var p = new Platform();
        var user = p.Admins.SignedIn("google", "g-1", "太郎");
        var bind = Rand.Token();
        var ticket = p.Admins.IssueTicket(p.A, Sessions.Hash(bind), user);
        // DB にはハッシュだけ
        Assert.AreEqual(0, p.Scalar($"SELECT COUNT(*) FROM login_ticket WHERE tokenHash = '{ticket}'"));
        Assert.AreEqual(user, p.Admins.Redeem(ticket, p.A, bind));
        Assert.IsNull(p.Admins.Redeem(ticket, p.A, bind));
    }

    [TestMethod]
    public void 外れた券も消える_別の店_別のbind_bind無し_期限切れ()
    {
        using var p = new Platform();
        var user = p.Admins.SignedIn("google", "g-1", "太郎");
        var bind = Rand.Token();
        foreach (var (shop, given) in new[] { (p.B, bind), (p.A, Rand.Token()), (p.A, (string?)null) })
        {
            var ticket = p.Admins.IssueTicket(p.A, Sessions.Hash(bind), user);
            Assert.IsNull(p.Admins.Redeem(ticket, shop, given));
            // 外れた券は、そのあと正しく使おうとしても通らない
            Assert.IsNull(p.Admins.Redeem(ticket, p.A, bind));
        }
        var old = p.Admins.IssueTicket(p.A, Sessions.Hash(bind), user);
        p.Exec("UPDATE login_ticket SET expiresAt = 1");
        Assert.IsNull(p.Admins.Redeem(old, p.A, bind));
    }

    [TestMethod]
    public void 控えは今の店と種類でだけ引け_メンバーから外すとすぐ通らず_足し直しても戻らない()
    {
        using var p = new Platform();
        var user = p.Admins.SignedIn("google", "g-1", "太郎");
        // メンバーでなければ控えは作らない
        Assert.IsNull(p.Admins.CreateSession(p.A, user));
        p.Admins.AddMember(p.A, user, "owner");
        var token = p.Admins.CreateSession(p.A, user)!;
        Assert.AreEqual("admin", p.Admins.Find(token, p.A)?.Role);
        Assert.AreEqual("太郎", p.Admins.Find(token, p.A)?.Name);
        Assert.IsNull(p.Admins.Find(token, p.B));
        // 買う人の控えとしては引けない
        p.Exec("UPDATE session SET kind = 'buyer'");
        Assert.IsNull(p.Admins.Find(token, p.A));
        p.Exec("UPDATE session SET kind = 'admin'");
        // 役は毎回 member から
        p.Admins.AddMember(p.A, user, "staff");
        Assert.AreEqual("staff", p.Admins.Find(token, p.A)?.Role);
        p.Admins.RemoveMember(p.A, user);
        Assert.IsNull(p.Admins.Find(token, p.A));
        p.Admins.AddMember(p.A, user, "admin");
        Assert.IsNull(p.Admins.Find(token, p.A));
        // DB にトークンはそのまま無い
        Assert.AreEqual(0, p.Scalar($"SELECT COUNT(*) FROM session WHERE tokenHash = '{token}'"));
        Assert.Throws<ArgumentException>(() => p.Admins.AddMember(p.A, user, "root"));
    }

    [TestMethod]
    public void 同じproviderとsubjectは同じ人で名前は書き替わる()
    {
        using var p = new Platform();
        var a = p.Admins.SignedIn("google", "g-1", "太郎");
        Assert.AreEqual(a, p.Admins.SignedIn("google", "g-1", "太郎 2"));
        Assert.AreNotEqual(a, p.Admins.SignedIn("microsoft", "g-1", "太郎"));
        Assert.AreEqual(1, p.Scalar($"SELECT COUNT(*) FROM admin_user WHERE name = '太郎 2'"));
    }

    // ---- 通しで (偽の Google・auth. の枝・店) ----

    /// <summary>アプリと同じ入口と門と窓口。要求は 127.0.0.1 へ送り、URL の Host を Host ヘッダに載せる</summary>
    internal sealed class App : IAsyncDisposable
    {
        public required Platform P { get; init; }
        public required OidcLoginTests.FakeIdp Idp { get; init; }
        /// <summary>偽の Microsoft (Entra ID の common の形)</summary>
        public required OidcLoginTests.FakeIdp Ms { get; init; }
        public required WebApplication Web { get; init; }
        public required HttpClient Client { get; init; }
        /// <summary>Host ごとのクッキー (Secure を http でも送る。テストの外の約束はしない)</summary>
        public Dictionary<string, Dictionary<string, string>> Jar { get; } = [];

        public static async Task<App> Start(bool google = true, bool microsoft = true, string? platformAdmins = null)
        {
            var p = new Platform(platformAdmins);
            var idp = await OidcLoginTests.FakeIdp.Start();
            var ms = await OidcLoginTests.FakeIdp.Start(microsoft: true);
            var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Host.UseDefaultServiceProvider(o => { o.ValidateScopes = true; o.ValidateOnBuild = true; });
            b.Services.AddNorenShop(p.Shops);
            var single = new OidcConfig();
            b.Services.AddNorenOidc(single);
            b.Services.AddAdminLogin(p.Config, single,
                google ? new AdminIdp(AdminLogin.Google, idp.Issuer, OidcLoginTests.ClientId, OidcLoginTests.ClientSecret) : null,
                microsoft ? new AdminIdp(AdminLogin.Microsoft, ms.Issuer, OidcLoginTests.ClientId, OidcLoginTests.ClientSecret) : null);
            var web = b.Build();
            web.UseFrameDeny();
            web.UseAuthHost(p.Config);
            web.UsePlatformHost(p.Config);
            web.UseShop();
            web.UseCrossOriginGuard();
            web.UseAuthentication();
            web.UseAuthGate();
            web.MapAuth(p.Config);
            web.MapGet("/admin/{**rest}", () => "admin page");
            web.MapGet("/staff/{**rest}", () => "staff page");
            await web.StartAsync();
            return new App { P = p, Idp = idp, Ms = ms, Web = web, Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) };
        }

        public async Task<HttpResponseMessage> Send(HttpMethod method, string url, Action<HttpRequestMessage>? edit = null)
        {
            var u = new Uri(url);
            // 偽の IdP はそのまま、店と auth は 127.0.0.1 へ
            var local = u.Host.EndsWith(Base, StringComparison.Ordinal);
            var target = local ? new Uri(Web.Urls.First() + u.PathAndQuery) : u;
            using var req = new HttpRequestMessage(method, target);
            if (local)
            {
                req.Headers.Host = u.Host;
                if (Jar.TryGetValue(u.Host, out var jar) && jar.Count > 0)
                    req.Headers.Add("Cookie", string.Join("; ", jar.Select(kv => $"{kv.Key}={kv.Value}")));
            }
            edit?.Invoke(req);
            var res = await Client.SendAsync(req);
            if (local && res.Headers.TryGetValues("Set-Cookie", out var cookies))
            {
                var jar2 = Jar.TryGetValue(u.Host, out var j) ? j : Jar[u.Host] = [];
                foreach (var c in cookies)
                {
                    var pair = c.Split(';')[0];
                    var eq = pair.IndexOf('=', StringComparison.Ordinal);
                    var (name, value) = (pair[..eq], pair[(eq + 1)..]);
                    if (value == "" || c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)) jar2.Remove(name);
                    else jar2[name] = value;
                }
            }
            return res;
        }

        public Task<HttpResponseMessage> Get(string url, Action<HttpRequestMessage>? edit = null) => Send(HttpMethod.Get, url, edit);

        /// <summary>店のボタンから、券を持って店へ戻る直前 (/login/complete の URL) まで</summary>
        public async Task<string> ToTicket(string shop = "a", string to = "/admin/x", string? provider = null)
        {
            using var callback = await ToCallback(shop, to, provider);
            Assert.AreEqual(302, (int)callback.StatusCode);
            return callback.Headers.Location!.ToString();
        }

        /// <summary>店のボタンから IdP を回り、auth の戻り (/oidc/&lt;provider&gt;) の応答まで</summary>
        public async Task<HttpResponseMessage> ToCallback(string shop = "a", string to = "/admin/x", string? provider = null)
        {
            using var start = await Send(HttpMethod.Post, $"https://{shop}.{Base}/login/start", r =>
            {
                r.Headers.Add("Origin", $"https://{shop}.{Base}");
                r.Content = new FormUrlEncodedContent(provider is null ? [new("to", to)] : [new("to", to), new("provider", provider)]);
            });
            Assert.AreEqual(303, (int)start.StatusCode);
            var auth = start.Headers.Location!.ToString();
            Assert.StartsWith($"https://auth.{Base}/start?", auth);
            using var challenge = await Get(auth);
            var idp = provider == AdminLogin.Microsoft ? Ms : Idp;
            Assert.StartsWith($"{idp.Issuer}/authorize?", challenge.Headers.Location!.ToString());
            Assert.Contains("prompt=select_account", challenge.Headers.Location!.ToString());
            using var authorize = await Get(challenge.Headers.Location!.ToString());
            var back = authorize.Headers.Location!.ToString();
            Assert.StartsWith($"https://auth.{Base}/oidc/{provider ?? AdminLogin.Google}?", back);
            return await Get(back);
        }

        public Task<HttpResponseMessage> Complete(string url) => Get(url, r => r.Headers.Add("Sec-Fetch-Dest", "document"));

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Web.DisposeAsync();
            await Idp.DisposeAsync();
            await Ms.DisposeAsync();
            P.Dispose();
        }
    }

    static long Member(App app, string shopId, string role)
    {
        // 偽の IdP の sub は user-1
        var user = app.P.Admins.SignedIn(AdminLogin.Google, "user-1", "");
        app.P.Admins.AddMember(shopId, user, role);
        return user;
    }

    [TestMethod]
    public async Task メンバーはGoogleで店に入れて_券は2度使えず_別の店では入っていない()
    {
        await using var app = await App.Start();
        Member(app, app.P.A, "owner");
        var complete = await app.ToTicket();
        Assert.StartsWith($"https://a.{Base}/login/complete?t=", complete);
        using var done = await app.Complete(complete);
        Assert.AreEqual(302, (int)done.StatusCode);
        Assert.AreEqual("/admin/x", done.Headers.Location!.ToString());
        Assert.IsTrue(app.Jar[$"a.{Base}"].ContainsKey("__Host-noren_session"));
        Assert.IsFalse(app.Jar[$"a.{Base}"].ContainsKey("__Host-noren_handoff"));
        using var admin = await app.Get($"https://a.{Base}/admin", r => r.Headers.Accept.ParseAdd("text/html"));
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
        // auth に控えは無い (IdP の名前を DB に書いた)
        Assert.AreEqual(1, app.P.Scalar("SELECT COUNT(*) FROM admin_user WHERE name = 'テスト 太郎'"));

        // 同じ券をもう一度
        using var again = await app.Complete(complete);
        Assert.AreEqual(HttpStatusCode.Forbidden, again.StatusCode);

        // a の控えを b へ持って行っても通らない
        app.Jar[$"b.{Base}"] = new() { ["__Host-noren_session"] = app.Jar[$"a.{Base}"]["__Host-noren_session"] };
        using var other = await app.Get($"https://b.{Base}/admin", r => r.Headers.Accept.ParseAdd("text/html"));
        Assert.AreEqual(302, (int)other.StatusCode);
        Assert.StartsWith("/login?to=", other.Headers.Location!.ToString());
    }

    [TestMethod]
    public async Task 別の店の券や_クッキーの無いブラウザでは入れない()
    {
        await using var app = await App.Start();
        Member(app, app.P.A, "owner");
        Member(app, app.P.B, "owner");
        // a で取った券を b で使う
        var complete = await app.ToTicket("a");
        app.Jar[$"b.{Base}"] = new(app.Jar[$"a.{Base}"]);
        using var wrongShop = await app.Complete(complete.Replace($"https://a.{Base}", $"https://b.{Base}", StringComparison.Ordinal));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongShop.StatusCode);
        // 外れた券は消えている
        using var after = await app.Complete(complete);
        Assert.AreEqual(HttpStatusCode.Forbidden, after.StatusCode);

        // 別のブラウザ (handoff のクッキーが無い) に券を渡しても入れない (ログインの CSRF)
        var stolen = await app.ToTicket("a");
        app.Jar.Remove($"a.{Base}");
        using var csrf = await app.Complete(stolen);
        Assert.AreEqual(HttpStatusCode.Forbidden, csrf.StatusCode);
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM session"));

        // 画像などから踏ませても使えない (PR 9 の GET の一覧)
        var embedded = await app.ToTicket("a");
        using var img = await app.Get(embedded, r => r.Headers.Add("Sec-Fetch-Dest", "image"));
        Assert.AreEqual(HttpStatusCode.Forbidden, img.StatusCode);
    }

    [TestMethod]
    public async Task メンバーでない人とスタッフ()
    {
        await using var app = await App.Start();
        using var none = await app.Complete(await app.ToTicket());
        Assert.AreEqual(HttpStatusCode.Forbidden, none.StatusCode);
        Assert.Contains("メンバーではありません", await none.Content.ReadAsStringAsync());

        Member(app, app.P.A, "staff");
        using var staff = await app.Complete(await app.ToTicket(to: "/"));
        Assert.AreEqual("/staff", staff.Headers.Location!.ToString());
        using var admin = await app.Get($"https://a.{Base}/admin");
        Assert.AreEqual(HttpStatusCode.Forbidden, admin.StatusCode);
        using var staffPage = await app.Get($"https://a.{Base}/staff/x");
        Assert.AreEqual(HttpStatusCode.OK, staffPage.StatusCode);

        // ログアウトで control の控えが消える
        using var logout = await app.Send(HttpMethod.Post, $"https://a.{Base}/logout", r => r.Headers.Add("Origin", $"https://a.{Base}"));
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM session"));
    }

    [TestMethod]
    public async Task メンバーでない人のログインでは前の控えは残り_メンバーなら入れ替わる()
    {
        await using var app = await App.Start();
        Member(app, app.P.A, "staff");
        using var first = await app.Complete(await app.ToTicket(to: "/staff"));
        var before = app.Jar[$"a.{Base}"]["__Host-noren_session"];
        app.Idp.Claims = c => c["sub"] = "someone-else";
        using var refused = await app.Complete(await app.ToTicket(to: "/staff"));
        Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.IsNotNull(app.P.Admins.Find(before, app.P.A));
        app.Idp.Claims = _ => { };
        using var again = await app.Complete(await app.ToTicket(to: "/staff"));
        Assert.IsNull(app.P.Admins.Find(before, app.P.A));
        Assert.AreEqual(1, app.P.Scalar("SELECT COUNT(*) FROM session"));
    }

    [TestMethod]
    public async Task 別の店からのログインの始めは403でクッキーを付けない()
    {
        await using var app = await App.Start();
        using var res = await app.Send(HttpMethod.Post, $"https://a.{Base}/login/start", r =>
        {
            r.Headers.Add("Origin", $"https://b.{Base}");
            r.Content = new FormUrlEncodedContent([new("to", "/admin")]);
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.IsFalse(app.Jar.ContainsKey($"a.{Base}"));
    }

    [TestMethod]
    public async Task ASCIIでない戻り先でもログインが終わる()
    {
        await using var app = await App.Start();
        Member(app, app.P.A, "admin");
        var complete = await app.ToTicket(to: "/admin/あ");
        using var done = await app.Complete(complete);
        Assert.AreEqual(302, (int)done.StatusCode);
        Assert.AreEqual("/admin/%E3%81%82", done.Headers.Location!.OriginalString);
        Assert.IsTrue(app.Jar[$"a.{Base}"].ContainsKey("__Host-noren_session"));
        // 券の URL の to に ASCII でない文字を入れても 500 にならない
        using var raw = await app.Complete((await app.ToTicket()).Replace("&to=%2Fadmin%2Fx", "&to=%2F%E3%81%84", StringComparison.Ordinal));
        Assert.AreEqual("/%E3%81%84", raw.Headers.Location!.OriginalString);
    }

    [TestMethod]
    public async Task 外への戻り先は使わず_券は店の正式なoriginへ()
    {
        await using var app = await App.Start();
        Member(app, app.P.A, "admin");
        var complete = await app.ToTicket(to: "https://evil.example/x");
        Assert.StartsWith($"https://a.{Base}/login/complete?", complete);
        Assert.EndsWith("&to=%2F", complete);
        // 券の URL の to を書き替えても店の中のパスだけ
        using var done = await app.Complete(complete.Replace("&to=%2F", "&to=%2F%09%2Fevil.example", StringComparison.Ordinal));
        Assert.AreEqual("/admin", done.Headers.Location!.ToString());
    }

    [TestMethod]
    public async Task authのHostは窓口だけで_店のHostのIdPの戻りは404()
    {
        await using var app = await App.Start();
        foreach (var path in new[] { "/", "/admin", "/login", "/oidc", "/api/stripe/webhook" })
        {
            using var res = await app.Get($"https://auth.{Base}{path}");
            Assert.AreEqual(HttpStatusCode.NotFound, res.StatusCode);
        }
        using var callback = await app.Get($"https://a.{Base}/oidc/google?code=x&state=y");
        Assert.AreEqual(HttpStatusCode.NotFound, callback.StatusCode);
        var bind = Sessions.Hash("x");
        using var unknown = await app.Get($"https://auth.{Base}/start?shop=0123456789abcdef0123456789abcdef&bind={bind}");
        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        using var badBind = await app.Get($"https://auth.{Base}/start?shop={app.P.A}&bind=short");
        Assert.AreEqual(HttpStatusCode.BadRequest, badBind.StatusCode);
        using var ok = await app.Get($"https://auth.{Base}/start?shop={app.P.A}&bind={bind}");
        Assert.AreEqual(302, (int)ok.StatusCode);
        // ハンドラのクッキーは __Host- で Secure・Path=/
        foreach (var c in ok.Headers.GetValues("Set-Cookie"))
        {
            Assert.StartsWith("__Host-noren_", c);
            Assert.Contains("secure", c, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/;", c, StringComparison.OrdinalIgnoreCase);
        }
    }
}

/// <summary>店の管理者の Microsoft (docs/saas.md の「PR 10b」)。Entra ID の common の形の偽の IdP で</summary>
[TestClass]
public class MicrosoftLoginTests
{
    const string Base = "shop.test";
    const string OtherTid = "33333333-3333-3333-3333-333333333333";

    [TestMethod]
    public async Task Microsoftで入れて_人の鍵はtidとoid_毎回アカウントを選ばせる()
    {
        await using var app = await AdminLoginTests.App.Start();
        var key = $"{OidcLoginTests.FakeIdp.Tid}:{OidcLoginTests.FakeIdp.Oid}";
        app.P.Admins.AddMember(app.P.A, app.P.Admins.SignedIn(AdminLogin.Microsoft, key, ""), "owner");
        using var done = await app.Complete(await app.ToTicket(provider: AdminLogin.Microsoft));
        Assert.AreEqual(302, (int)done.StatusCode);
        Assert.AreEqual("/admin/x", done.Headers.Location!.ToString());
        Assert.AreEqual("select_account", app.Ms.Prompt);
        Assert.AreEqual($"https://auth.{Base}/oidc/microsoft", app.Ms.RedirectUri);
        Assert.AreEqual(1, app.P.Scalar($"SELECT COUNT(*) FROM admin_user WHERE provider = 'microsoft' AND subject = '{key}' AND name = 'テスト 太郎'"));
        // Google の同じ sub の人とは別 (アドレスでもつながない)
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM admin_user WHERE subject = 'user-1'"));
    }

    [TestMethod]
    public async Task 同じoidでも別のテナントは別の人()
    {
        await using var app = await AdminLoginTests.App.Start();
        app.P.Admins.AddMember(app.P.A, app.P.Admins.SignedIn(AdminLogin.Microsoft, $"{OidcLoginTests.FakeIdp.Tid}:{OidcLoginTests.FakeIdp.Oid}", ""), "owner");
        app.Ms.Claims = c =>
        {
            c["tid"] = OtherTid;
            c["iss"] = app.Ms.TenantIssuer(OtherTid);
        };
        using var other = await app.Complete(await app.ToTicket(provider: AdminLogin.Microsoft));
        Assert.AreEqual(System.Net.HttpStatusCode.Forbidden, other.StatusCode);
        Assert.Contains("メンバーではありません", await other.Content.ReadAsStringAsync());
        Assert.AreEqual(1, app.P.Scalar($"SELECT COUNT(*) FROM admin_user WHERE subject = '{OtherTid}:{OidcLoginTests.FakeIdp.Oid}'"));
    }

    static void Edit(string name, OidcLoginTests.FakeIdp idp, Dictionary<string, object> c)
    {
        switch (name)
        {
            case "iss のテナントと tid が違う":
                c["iss"] = idp.TenantIssuer(OtherTid);
                break;
            case "tid が無い":
                c.Remove("tid");
                break;
            case "oid が無い":
                c.Remove("oid");
                break;
            case "oid が空":
                c["oid"] = "";
                break;
            case "v1 の発行元":
                c["iss"] = $"https://sts.windows.net/{OidcLoginTests.FakeIdp.Tid}/";
                c["ver"] = "1.0";
                break;
            case "common のままの発行元":
                c["iss"] = idp.Issuer;
                break;
            default:
                throw new ArgumentException(name);
        }
    }

    [TestMethod]
    [DataRow("iss のテナントと tid が違う")]
    [DataRow("tid が無い")]
    [DataRow("oid が無い")]
    [DataRow("oid が空")]
    [DataRow("v1 の発行元")]
    [DataRow("common のままの発行元")]
    public async Task 断るトークン(string name)
    {
        await using var app = await AdminLoginTests.App.Start();
        app.Ms.Claims = c => Edit(name, app.Ms, c);
        using var res = await app.ToCallback(provider: AdminLogin.Microsoft);
        Assert.AreEqual(System.Net.HttpStatusCode.Forbidden, res.StatusCode, name);
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM login_ticket"));
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM admin_user"));
    }

    [TestMethod]
    public async Task jwksの鍵が別のテナントのものなら断る()
    {
        await using var app = await AdminLoginTests.App.Start();
        app.Ms.KeyIssuer = app.Ms.TenantIssuer(OtherTid);
        using var res = await app.ToCallback(provider: AdminLogin.Microsoft);
        Assert.AreEqual(System.Net.HttpStatusCode.Forbidden, res.StatusCode);
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM admin_user"));
    }

    [TestMethod]
    public async Task providerは設定のあるものだけで_無ければGoogle()
    {
        // Microsoft だけ: provider の無いボタン (Google) と知らない値は 400 で、Microsoft では入れる
        await using var ms = await AdminLoginTests.App.Start(google: false);
        foreach (var provider in new[] { null, "google", "apple", "" })
        {
            using var res = await ms.Send(HttpMethod.Post, $"https://a.{Base}/login/start", r =>
            {
                r.Headers.Add("Origin", $"https://a.{Base}");
                r.Content = new FormUrlEncodedContent(provider is null ? [new("to", "/admin")] : [new("to", "/admin"), new("provider", provider)]);
            });
            Assert.AreEqual(System.Net.HttpStatusCode.BadRequest, res.StatusCode, provider ?? "(無し)");
            Assert.IsFalse(ms.Jar.ContainsKey($"a.{Base}"));
        }
        var bind = Sessions.Hash("x");
        foreach (var provider in new[] { "", "&provider=google", "&provider=apple" })
        {
            using var res = await ms.Get($"https://auth.{Base}/start?shop={ms.P.A}&bind={bind}{provider}");
            Assert.AreEqual(System.Net.HttpStatusCode.BadRequest, res.StatusCode, provider);
        }
        Assert.AreEqual(302, (int)(await ms.ToCallback(provider: AdminLogin.Microsoft)).StatusCode);

        // Google だけ: microsoft は 400、provider が無ければ Google
        await using var google = await AdminLoginTests.App.Start(microsoft: false);
        using var refused = await google.Get($"https://auth.{Base}/start?shop={google.P.A}&bind={bind}&provider=microsoft");
        Assert.AreEqual(System.Net.HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.AreEqual(302, (int)(await google.ToCallback()).StatusCode);
        // 店の Host の /oidc/microsoft は 404
        using var callback = await google.Get($"https://a.{Base}/oidc/microsoft?code=x&state=y");
        Assert.AreEqual(System.Net.HttpStatusCode.NotFound, callback.StatusCode);
    }
}

[TestClass]
public class AdminIdpTests
{
    [TestMethod]
    [DataRow("GOOGLE")]
    [DataRow("MICROSOFT")]
    public void 偽の発行元はlocalhostのときだけ受ける(string prefix)
    {
        Func<string, string?> Env(string? issuer) => n => n == $"{prefix}_CLIENT_ID" ? "id" : n == $"{prefix}_CLIENT_SECRET" ? "secret" : n == $"{prefix}_ISSUER" ? issuer : null;
        Func<Func<string, string?>, SaasConfig, AdminIdp?> from = prefix == "GOOGLE" ? AdminIdp.Google : AdminIdp.Microsoft;
        var real = prefix == "GOOGLE" ? AdminIdp.GoogleIssuer : AdminIdp.MicrosoftIssuer;
        var prod = new SaasConfig("shop.example", "c.db", "shops");
        var local = new SaasConfig("localhost:4176", "c.db", "shops");
        Assert.AreEqual(real, from(Env(null), prod)!.Issuer);
        Assert.AreEqual(prefix.ToLowerInvariant(), from(Env(null), prod)!.Provider);
        Assert.AreEqual("http://127.0.0.1:1/idp", from(Env("http://127.0.0.1:1/idp"), local)!.Issuer);
        Assert.Throws<InvalidOperationException>(() => from(Env("http://127.0.0.1:1/idp"), prod));
        Assert.IsNull(from(_ => null, prod));
    }
}

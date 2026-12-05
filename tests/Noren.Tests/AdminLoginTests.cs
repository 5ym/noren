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

    [Test]
    public async Task 券は1回きりで_合うbindと店のときだけ通る()
    {
        using var p = new Platform();
        var user = p.Admins.SignedIn("google", "g-1", "太郎");
        var bind = Rand.Token();
        var ticket = p.Admins.IssueTicket(p.A, Sessions.Hash(bind), user);
        // DB にはハッシュだけ
        await Assert.That(p.Scalar($"SELECT COUNT(*) FROM login_ticket WHERE tokenHash = '{ticket}'")).IsEqualTo(0);
        await Assert.That(p.Admins.Redeem(ticket, p.A, bind)).IsEqualTo(user);
        await Assert.That(p.Admins.Redeem(ticket, p.A, bind)).IsNull();
    }

    [Test]
    public async Task 外れた券も消える_別の店_別のbind_bind無し_期限切れ()
    {
        using var p = new Platform();
        var user = p.Admins.SignedIn("google", "g-1", "太郎");
        var bind = Rand.Token();
        foreach (var (shop, given) in new[] { (p.B, bind), (p.A, Rand.Token()), (p.A, (string?)null) })
        {
            var ticket = p.Admins.IssueTicket(p.A, Sessions.Hash(bind), user);
            await Assert.That(p.Admins.Redeem(ticket, shop, given)).IsNull();
            // 外れた券は、そのあと正しく使おうとしても通らない
            await Assert.That(p.Admins.Redeem(ticket, p.A, bind)).IsNull();
        }
        var old = p.Admins.IssueTicket(p.A, Sessions.Hash(bind), user);
        p.Exec("UPDATE login_ticket SET expiresAt = 1");
        await Assert.That(p.Admins.Redeem(old, p.A, bind)).IsNull();
    }

    [Test]
    public async Task 控えは今の店と種類でだけ引け_メンバーから外すとすぐ通らず_足し直しても戻らない()
    {
        using var p = new Platform();
        var user = p.Admins.SignedIn("google", "g-1", "太郎");
        // メンバーでなければ控えは作らない
        await Assert.That(p.Admins.CreateSession(p.A, user)).IsNull();
        p.Admins.AddMember(p.A, user, "owner");
        var token = p.Admins.CreateSession(p.A, user)!;
        await Assert.That(p.Admins.Find(token, p.A)?.Role).IsEqualTo("admin");
        await Assert.That(p.Admins.Find(token, p.A)?.Name).IsEqualTo("太郎");
        await Assert.That(p.Admins.Find(token, p.B)).IsNull();
        // 買う人の控えとしては引けない
        p.Exec("UPDATE session SET kind = 'buyer'");
        await Assert.That(p.Admins.Find(token, p.A)).IsNull();
        p.Exec("UPDATE session SET kind = 'admin'");
        // 役は毎回 member から
        p.Admins.AddMember(p.A, user, "staff");
        await Assert.That(p.Admins.Find(token, p.A)?.Role).IsEqualTo("staff");
        p.Admins.RemoveMember(p.A, user);
        await Assert.That(p.Admins.Find(token, p.A)).IsNull();
        p.Admins.AddMember(p.A, user, "admin");
        await Assert.That(p.Admins.Find(token, p.A)).IsNull();
        // DB にトークンはそのまま無い
        await Assert.That(p.Scalar($"SELECT COUNT(*) FROM session WHERE tokenHash = '{token}'")).IsEqualTo(0);
        await Assert.That(() => p.Admins.AddMember(p.A, user, "root")).Throws<ArgumentException>();
    }

    [Test]
    public async Task 同じproviderとsubjectは同じ人で名前は書き替わる()
    {
        using var p = new Platform();
        var a = p.Admins.SignedIn("google", "g-1", "太郎");
        await Assert.That(p.Admins.SignedIn("google", "g-1", "太郎 2")).IsEqualTo(a);
        await Assert.That(p.Admins.SignedIn("microsoft", "g-1", "太郎")).IsNotEqualTo(a);
        await Assert.That(p.Scalar($"SELECT COUNT(*) FROM admin_user WHERE name = '太郎 2'")).IsEqualTo(1);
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
            await Assert.That((int)callback.StatusCode).IsEqualTo(302);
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
            await Assert.That((int)start.StatusCode).IsEqualTo(303);
            var auth = start.Headers.Location!.ToString();
            await Assert.That(auth).StartsWith($"https://auth.{Base}/start?");
            using var challenge = await Get(auth);
            var idp = provider == AdminLogin.Microsoft ? Ms : Idp;
            await Assert.That(challenge.Headers.Location!.ToString()).StartsWith($"{idp.Issuer}/authorize?");
            await Assert.That(challenge.Headers.Location!.ToString()).Contains("prompt=select_account");
            using var authorize = await Get(challenge.Headers.Location!.ToString());
            var back = authorize.Headers.Location!.ToString();
            await Assert.That(back).StartsWith($"https://auth.{Base}/oidc/{provider ?? AdminLogin.Google}?");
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

    [Test]
    public async Task メンバーはGoogleで店に入れて_券は2度使えず_別の店では入っていない()
    {
        await using var app = await App.Start();
        Member(app, app.P.A, "owner");
        var complete = await app.ToTicket();
        await Assert.That(complete).StartsWith($"https://a.{Base}/login/complete?t=");
        using var done = await app.Complete(complete);
        await Assert.That((int)done.StatusCode).IsEqualTo(302);
        await Assert.That(done.Headers.Location!.ToString()).IsEqualTo("/admin/x");
        await Assert.That(app.Jar[$"a.{Base}"].ContainsKey("__Host-noren_session")).IsTrue();
        await Assert.That(app.Jar[$"a.{Base}"].ContainsKey("__Host-noren_handoff")).IsFalse();
        using var admin = await app.Get($"https://a.{Base}/admin", r => r.Headers.Accept.ParseAdd("text/html"));
        await Assert.That(admin.StatusCode).IsEqualTo(HttpStatusCode.OK);
        // auth に控えは無い (IdP の名前を DB に書いた)
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM admin_user WHERE name = 'テスト 太郎'")).IsEqualTo(1);

        // 同じ券をもう一度
        using var again = await app.Complete(complete);
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);

        // a の控えを b へ持って行っても通らない
        app.Jar[$"b.{Base}"] = new() { ["__Host-noren_session"] = app.Jar[$"a.{Base}"]["__Host-noren_session"] };
        using var other = await app.Get($"https://b.{Base}/admin", r => r.Headers.Accept.ParseAdd("text/html"));
        await Assert.That((int)other.StatusCode).IsEqualTo(302);
        await Assert.That(other.Headers.Location!.ToString()).StartsWith("/login?to=");
    }

    [Test]
    public async Task 別の店の券や_クッキーの無いブラウザでは入れない()
    {
        await using var app = await App.Start();
        Member(app, app.P.A, "owner");
        Member(app, app.P.B, "owner");
        // a で取った券を b で使う
        var complete = await app.ToTicket("a");
        app.Jar[$"b.{Base}"] = new(app.Jar[$"a.{Base}"]);
        using var wrongShop = await app.Complete(complete.Replace($"https://a.{Base}", $"https://b.{Base}", StringComparison.Ordinal));
        await Assert.That(wrongShop.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        // 外れた券は消えている
        using var after = await app.Complete(complete);
        await Assert.That(after.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);

        // 別のブラウザ (handoff のクッキーが無い) に券を渡しても入れない (ログインの CSRF)
        var stolen = await app.ToTicket("a");
        app.Jar.Remove($"a.{Base}");
        using var csrf = await app.Complete(stolen);
        await Assert.That(csrf.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM session")).IsEqualTo(0);

        // 画像などから踏ませても使えない (PR 9 の GET の一覧)
        var embedded = await app.ToTicket("a");
        using var img = await app.Get(embedded, r => r.Headers.Add("Sec-Fetch-Dest", "image"));
        await Assert.That(img.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task メンバーでない人とスタッフ()
    {
        await using var app = await App.Start();
        using var none = await app.Complete(await app.ToTicket());
        await Assert.That(none.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await none.Content.ReadAsStringAsync()).Contains("メンバーではありません");

        Member(app, app.P.A, "staff");
        using var staff = await app.Complete(await app.ToTicket(to: "/"));
        await Assert.That(staff.Headers.Location!.ToString()).IsEqualTo("/staff");
        using var admin = await app.Get($"https://a.{Base}/admin");
        await Assert.That(admin.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var staffPage = await app.Get($"https://a.{Base}/staff/x");
        await Assert.That(staffPage.StatusCode).IsEqualTo(HttpStatusCode.OK);

        // ログアウトで control の控えが消える
        using var logout = await app.Send(HttpMethod.Post, $"https://a.{Base}/logout", r => r.Headers.Add("Origin", $"https://a.{Base}"));
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM session")).IsEqualTo(0);
    }

    [Test]
    public async Task メンバーでない人のログインでは前の控えは残り_メンバーなら入れ替わる()
    {
        await using var app = await App.Start();
        Member(app, app.P.A, "staff");
        using var first = await app.Complete(await app.ToTicket(to: "/staff"));
        var before = app.Jar[$"a.{Base}"]["__Host-noren_session"];
        app.Idp.Claims = c => c["sub"] = "someone-else";
        using var refused = await app.Complete(await app.ToTicket(to: "/staff"));
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(app.P.Admins.Find(before, app.P.A)).IsNotNull();
        app.Idp.Claims = _ => { };
        using var again = await app.Complete(await app.ToTicket(to: "/staff"));
        await Assert.That(app.P.Admins.Find(before, app.P.A)).IsNull();
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM session")).IsEqualTo(1);
    }

    [Test]
    public async Task 別の店からのログインの始めは403でクッキーを付けない()
    {
        await using var app = await App.Start();
        using var res = await app.Send(HttpMethod.Post, $"https://a.{Base}/login/start", r =>
        {
            r.Headers.Add("Origin", $"https://b.{Base}");
            r.Content = new FormUrlEncodedContent([new("to", "/admin")]);
        });
        await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(app.Jar.ContainsKey($"a.{Base}")).IsFalse();
    }

    [Test]
    public async Task ASCIIでない戻り先でもログインが終わる()
    {
        await using var app = await App.Start();
        Member(app, app.P.A, "admin");
        var complete = await app.ToTicket(to: "/admin/あ");
        using var done = await app.Complete(complete);
        await Assert.That((int)done.StatusCode).IsEqualTo(302);
        await Assert.That(done.Headers.Location!.OriginalString).IsEqualTo("/admin/%E3%81%82");
        await Assert.That(app.Jar[$"a.{Base}"].ContainsKey("__Host-noren_session")).IsTrue();
        // 券の URL の to に ASCII でない文字を入れても 500 にならない
        using var raw = await app.Complete((await app.ToTicket()).Replace("&to=%2Fadmin%2Fx", "&to=%2F%E3%81%84", StringComparison.Ordinal));
        await Assert.That(raw.Headers.Location!.OriginalString).IsEqualTo("/%E3%81%84");
    }

    [Test]
    public async Task 外への戻り先は使わず_券は店の正式なoriginへ()
    {
        await using var app = await App.Start();
        Member(app, app.P.A, "admin");
        var complete = await app.ToTicket(to: "https://evil.example/x");
        await Assert.That(complete).StartsWith($"https://a.{Base}/login/complete?");
        await Assert.That(complete).EndsWith("&to=%2F");
        // 券の URL の to を書き替えても店の中のパスだけ
        using var done = await app.Complete(complete.Replace("&to=%2F", "&to=%2F%09%2Fevil.example", StringComparison.Ordinal));
        await Assert.That(done.Headers.Location!.ToString()).IsEqualTo("/admin");
    }

    [Test]
    public async Task authのHostは窓口だけで_店のHostのIdPの戻りは404()
    {
        await using var app = await App.Start();
        foreach (var path in new[] { "/", "/admin", "/login", "/oidc", "/api/stripe/webhook" })
        {
            using var res = await app.Get($"https://auth.{Base}{path}");
            await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        using var callback = await app.Get($"https://a.{Base}/oidc/google?code=x&state=y");
        await Assert.That(callback.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var bind = Sessions.Hash("x");
        using var unknown = await app.Get($"https://auth.{Base}/start?shop=0123456789abcdef0123456789abcdef&bind={bind}");
        await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var badBind = await app.Get($"https://auth.{Base}/start?shop={app.P.A}&bind=short");
        await Assert.That(badBind.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var ok = await app.Get($"https://auth.{Base}/start?shop={app.P.A}&bind={bind}");
        await Assert.That((int)ok.StatusCode).IsEqualTo(302);
        // ハンドラのクッキーは __Host- で Secure・Path=/
        foreach (var c in ok.Headers.GetValues("Set-Cookie"))
        {
            await Assert.That(c).StartsWith("__Host-noren_");
            await Assert.That(c).Contains("secure", StringComparison.OrdinalIgnoreCase);
            await Assert.That(c).Contains("path=/;", StringComparison.OrdinalIgnoreCase);
        }
    }
}

/// <summary>店の管理者の Microsoft (docs/saas.md の「PR 10b」)。Entra ID の common の形の偽の IdP で</summary>
public class MicrosoftLoginTests
{
    const string Base = "shop.test";
    const string OtherTid = "33333333-3333-3333-3333-333333333333";

    [Test]
    public async Task Microsoftで入れて_人の鍵はtidとoid_毎回アカウントを選ばせる()
    {
        await using var app = await AdminLoginTests.App.Start();
        var key = $"{OidcLoginTests.FakeIdp.Tid}:{OidcLoginTests.FakeIdp.Oid}";
        app.P.Admins.AddMember(app.P.A, app.P.Admins.SignedIn(AdminLogin.Microsoft, key, ""), "owner");
        using var done = await app.Complete(await app.ToTicket(provider: AdminLogin.Microsoft));
        await Assert.That((int)done.StatusCode).IsEqualTo(302);
        await Assert.That(done.Headers.Location!.ToString()).IsEqualTo("/admin/x");
        await Assert.That(app.Ms.Prompt).IsEqualTo("select_account");
        await Assert.That(app.Ms.RedirectUri).IsEqualTo($"https://auth.{Base}/oidc/microsoft");
        await Assert.That(app.P.Scalar($"SELECT COUNT(*) FROM admin_user WHERE provider = 'microsoft' AND subject = '{key}' AND name = 'テスト 太郎'")).IsEqualTo(1);
        // Google の同じ sub の人とは別 (アドレスでもつながない)
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM admin_user WHERE subject = 'user-1'")).IsEqualTo(0);
    }

    [Test]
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
        await Assert.That(other.StatusCode).IsEqualTo(System.Net.HttpStatusCode.Forbidden);
        await Assert.That(await other.Content.ReadAsStringAsync()).Contains("メンバーではありません");
        await Assert.That(app.P.Scalar($"SELECT COUNT(*) FROM admin_user WHERE subject = '{OtherTid}:{OidcLoginTests.FakeIdp.Oid}'")).IsEqualTo(1);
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

    [Test]
    [Arguments("iss のテナントと tid が違う")]
    [Arguments("tid が無い")]
    [Arguments("oid が無い")]
    [Arguments("oid が空")]
    [Arguments("v1 の発行元")]
    [Arguments("common のままの発行元")]
    public async Task 断るトークン(string name)
    {
        await using var app = await AdminLoginTests.App.Start();
        app.Ms.Claims = c => Edit(name, app.Ms, c);
        using var res = await app.ToCallback(provider: AdminLogin.Microsoft);
        await Assert.That(res.StatusCode).IsEqualTo(System.Net.HttpStatusCode.Forbidden).Because(name);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM login_ticket")).IsEqualTo(0);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM admin_user")).IsEqualTo(0);
    }

    [Test]
    public async Task jwksの鍵が別のテナントのものなら断る()
    {
        await using var app = await AdminLoginTests.App.Start();
        app.Ms.KeyIssuer = app.Ms.TenantIssuer(OtherTid);
        using var res = await app.ToCallback(provider: AdminLogin.Microsoft);
        await Assert.That(res.StatusCode).IsEqualTo(System.Net.HttpStatusCode.Forbidden);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM admin_user")).IsEqualTo(0);
    }

    [Test]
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
            await Assert.That(res.StatusCode).IsEqualTo(System.Net.HttpStatusCode.BadRequest).Because(provider ?? "(無し)");
            await Assert.That(ms.Jar.ContainsKey($"a.{Base}")).IsFalse();
        }
        var bind = Sessions.Hash("x");
        foreach (var provider in new[] { "", "&provider=google", "&provider=apple" })
        {
            using var res = await ms.Get($"https://auth.{Base}/start?shop={ms.P.A}&bind={bind}{provider}");
            await Assert.That(res.StatusCode).IsEqualTo(System.Net.HttpStatusCode.BadRequest).Because(provider);
        }
        await Assert.That((int)(await ms.ToCallback(provider: AdminLogin.Microsoft)).StatusCode).IsEqualTo(302);

        // Google だけ: microsoft は 400、provider が無ければ Google
        await using var google = await AdminLoginTests.App.Start(microsoft: false);
        using var refused = await google.Get($"https://auth.{Base}/start?shop={google.P.A}&bind={bind}&provider=microsoft");
        await Assert.That(refused.StatusCode).IsEqualTo(System.Net.HttpStatusCode.BadRequest);
        await Assert.That((int)(await google.ToCallback()).StatusCode).IsEqualTo(302);
        // 店の Host の /oidc/microsoft は 404
        using var callback = await google.Get($"https://a.{Base}/oidc/microsoft?code=x&state=y");
        await Assert.That(callback.StatusCode).IsEqualTo(System.Net.HttpStatusCode.NotFound);
    }
}

public class AdminIdpTests
{
    [Test]
    [Arguments("GOOGLE")]
    [Arguments("MICROSOFT")]
    public async Task 偽の発行元はlocalhostのときだけ受ける(string prefix)
    {
        Func<string, string?> Env(string? issuer) => n => n == $"{prefix}_CLIENT_ID" ? "id" : n == $"{prefix}_CLIENT_SECRET" ? "secret" : n == $"{prefix}_ISSUER" ? issuer : null;
        Func<Func<string, string?>, SaasConfig, AdminIdp?> from = prefix == "GOOGLE" ? AdminIdp.Google : AdminIdp.Microsoft;
        var real = prefix == "GOOGLE" ? AdminIdp.GoogleIssuer : AdminIdp.MicrosoftIssuer;
        var prod = new SaasConfig("shop.example", "c.db", "shops");
        var local = new SaasConfig("localhost:4176", "c.db", "shops");
        await Assert.That(from(Env(null), prod)!.Issuer).IsEqualTo(real);
        await Assert.That(from(Env(null), prod)!.Provider).IsEqualTo(prefix.ToLowerInvariant());
        await Assert.That(from(Env("http://127.0.0.1:1/idp"), local)!.Issuer).IsEqualTo("http://127.0.0.1:1/idp");
        await Assert.That(() => from(Env("http://127.0.0.1:1/idp"), prod)).Throws<InvalidOperationException>();
        await Assert.That(from(_ => null, prod)).IsNull();
    }
}

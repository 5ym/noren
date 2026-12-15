using Noren.Data;
using Noren.Services;

namespace Noren.Tests;

/// <summary>saas のプラットフォームの管理者・app. の画面・最初の owner の招待 (docs/saas.md の「PR 12b」)</summary>
[TestClass]
public class PlatformTests
{
    const string Base = "shop.test";
    const string App = $"https://app.{Base}";

    // 偽の Google の既定の sub は user-1
    internal const string Admin = "google:user-1";

    static readonly long Hour = (long)TimeSpan.FromHours(1).TotalMilliseconds;

    static Task<HttpResponseMessage> Post(AdminLoginTests.App app, string url, IEnumerable<KeyValuePair<string, string>> form, string? origin = App) =>
        app.Send(HttpMethod.Post, url, r =>
        {
            if (origin is not null) r.Headers.Add("Origin", origin);
            r.Content = new FormUrlEncodedContent(form);
        });

    /// <summary>app. のログインのボタンから IdP を回り、app. の /login/complete の URL まで</summary>
    static async Task<string> ToPlatformTicket(AdminLoginTests.App app, string provider = AdminLogin.Google)
    {
        using var start = await Post(app, $"{App}/login/start", [new("provider", provider)]);
        Assert.AreEqual(303, (int)start.StatusCode);
        var auth = start.Headers.Location!.ToString();
        Assert.StartsWith($"https://auth.{Base}/start?platform=1&", auth);
        using var challenge = await app.Get(auth);
        Assert.AreEqual(302, (int)challenge.StatusCode);
        using var authorize = await app.Get(challenge.Headers.Location!.ToString());
        using var callback = await app.Get(authorize.Headers.Location!.ToString());
        Assert.AreEqual(302, (int)callback.StatusCode);
        var complete = callback.Headers.Location!.ToString();
        Assert.StartsWith($"{App}/login/complete?t=", complete);
        return complete;
    }

    static async Task SignIn(AdminLoginTests.App app)
    {
        using var done = await app.Complete(await ToPlatformTicket(app));
        Assert.AreEqual(303, (int)done.StatusCode);
        Assert.IsTrue(app.Jar[$"app.{Base}"].ContainsKey("__Host-noren_platform"));
    }

    static async Task<string> NewShop(AdminLoginTests.App app, string slug)
    {
        using var res = await Post(app, $"{App}/shop", [new("slug", slug)]);
        Assert.AreEqual(200, (int)res.StatusCode);
        var html = await res.Content.ReadAsStringAsync();
        var start = html.IndexOf($"https://{slug}.{Base}/invite?t=", StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start);
        var end = html.IndexOf('"', start);
        return new Uri(html[start..end]).Query["?t=".Length..];
    }

    /// <summary>店の招待の確認の画面のボタンから IdP を回って店の /login/complete まで</summary>
    static async Task<HttpResponseMessage> Accept(AdminLoginTests.App app, string shop, string invite, string provider)
    {
        using var start = await Post(app, $"https://{shop}.{Base}/invite/start", [new("t", invite), new("provider", provider)], $"https://{shop}.{Base}");
        Assert.AreEqual(303, (int)start.StatusCode);
        using var challenge = await app.Get(start.Headers.Location!.ToString());
        Assert.AreEqual(302, (int)challenge.StatusCode);
        using var authorize = await app.Get(challenge.Headers.Location!.ToString());
        using var callback = await app.Get(authorize.Headers.Location!.ToString());
        Assert.AreEqual(302, (int)callback.StatusCode);
        return await app.Complete(callback.Headers.Location!.ToString());
    }

    // ---- 設定 ----

    [TestMethod]
    public void PLATFORM_ADMINSの形()
    {
        Assert.AreEqual(0, Platform.ParseAdmins(null).Count);
        Assert.AreEqual(0, Platform.ParseAdmins(" ").Count);
        var set = Platform.ParseAdmins("google:abc, microsoft:t-1:o-1");
        Assert.IsTrue(set.Contains("google:abc"));
        Assert.IsTrue(set.Contains("microsoft:t-1:o-1"));
        foreach (var bad in new[] { "abc", "github:abc", "google:", "google:a b", "google:abc,", "Google:abc", "google:a:b", "microsoft:abc", "microsoft:t:", "microsoft:t:o:x" })
            Assert.Throws<InvalidOperationException>(() => Platform.ParseAdmins(bad));
        // 起動の設定からも
        Assert.Throws<InvalidOperationException>(() => SaasConfig.From(n => n switch
        {
            "NOREN_MODE" => "saas",
            "SAAS_BASE_DOMAIN" => Base,
            "PLATFORM_ADMINS" => "github:abc",
            var other => SaasTests.MailEnv(other),
        }));
    }

    [TestMethod]
    public async Task PLATFORM_ADMINSが空なら誰も入れず_403に自分の鍵が出る()
    {
        await using var app = await AdminLoginTests.App.Start();
        using var home = await app.Get($"{App}/");
        Assert.AreEqual(200, (int)home.StatusCode);
        using var done = await app.Complete(await ToPlatformTicket(app));
        Assert.AreEqual(403, (int)done.StatusCode);
        Assert.Contains("PLATFORM_ADMINS に google:user-1 を入れて", await done.Content.ReadAsStringAsync());
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM session WHERE kind = 'platform'"));
        // 券や bind の外れでは鍵を出さない
        using var bad = await app.Complete($"{App}/login/complete?t=nope");
        Assert.DoesNotContain("google:", await bad.Content.ReadAsStringAsync());
    }

    // ---- ログインと控え ----

    [TestMethod]
    public async Task プラットフォームの管理者はappに入れて_券は2度使えない()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        using var before = await app.Get($"{App}/");
        Assert.DoesNotContain("新しい店", await before.Content.ReadAsStringAsync());
        var complete = await ToPlatformTicket(app);
        using var done = await app.Complete(complete);
        Assert.AreEqual(303, (int)done.StatusCode);
        Assert.IsTrue(app.Jar[$"app.{Base}"].ContainsKey("__Host-noren_platform"));
        Assert.IsFalse(app.Jar[$"app.{Base}"].ContainsKey("__Host-noren_handoff"));
        using var home = await app.Get($"{App}/");
        Assert.Contains("新しい店", await home.Content.ReadAsStringAsync());
        // 使った券をもう一度
        app.Jar[$"app.{Base}"].Remove("__Host-noren_platform");
        using var again = await app.Complete(complete);
        Assert.AreEqual(403, (int)again.StatusCode);
        Assert.IsFalse(app.Jar[$"app.{Base}"].ContainsKey("__Host-noren_platform"));
    }

    [TestMethod]
    public async Task PLATFORM_ADMINSにいない人は403で控えを作らない()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: "google:someone-else");
        using var done = await app.Complete(await ToPlatformTicket(app));
        Assert.AreEqual(403, (int)done.StatusCode);
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM session WHERE kind = 'platform'"));
        using var shop = await Post(app, $"{App}/shop", [new("slug", "d")]);
        Assert.AreEqual(403, (int)shop.StatusCode);
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM shop WHERE slug = 'd'"));
    }

    [TestMethod]
    public void 控えは12時間で切れ_PLATFORM_ADMINSから外すと次から通らない()
    {
        using var p = new AdminLoginTests.Platform(Admin);
        var user = p.Admins.SignedIn(AdminLogin.Google, "user-1", "運営");
        var bind = Rand.Token();
        var token = p.Shops.Platform.SignIn(p.Shops.Platform.IssueTicket(Sessions.Hash(bind), user), bind).Token!;
        Assert.AreEqual("運営", p.Shops.Platform.Find(token));
        // 外した設定で同じ DB を開く (起動し直し)
        var removed = new Platform(new Db(p.Config.ControlPath, Migrations.Control), Platform.ParseAdmins("google:other"));
        Assert.IsNull(removed.Find(token));
        Assert.AreEqual(Platform.Outcome.Forbidden, removed.NewShop(token, "d", s => s).Outcome);
        // 12 時間
        p.Exec($"UPDATE session SET createdAt = createdAt - {12 * Hour + 1} WHERE kind = 'platform'");
        Assert.IsNull(p.Shops.Platform.Find(token));
        Assert.AreEqual(Platform.Outcome.Forbidden, p.Shops.Platform.NewShop(token, "d", s => s).Outcome);
        Assert.AreEqual(0, p.Scalar("SELECT COUNT(*) FROM shop WHERE slug = 'd'"));
    }

    [TestMethod]
    public void 券は別のbind_bind無しで通らない()
    {
        using var p = new AdminLoginTests.Platform(Admin);
        var user = p.Admins.SignedIn(AdminLogin.Google, "user-1", "運営");
        var bind = Rand.Token();
        var ticket = p.Shops.Platform.IssueTicket(Sessions.Hash(bind), user);
        Assert.AreEqual(new Platform.SignInResult(null, null), p.Shops.Platform.SignIn(ticket, Rand.Token()));
        // 外れた券も消える
        Assert.AreEqual(new Platform.SignInResult(null, null), p.Shops.Platform.SignIn(ticket, bind));
        Assert.IsNull(p.Shops.Platform.SignIn(p.Shops.Platform.IssueTicket(Sessions.Hash(bind), user), null).Token);
    }

    // ---- 店との境目 ----

    [TestMethod]
    public async Task platformの券と控えは店で_店の券と控えはappで通らない()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        // 店 a の owner でもある
        var user = app.P.Admins.SignedIn(AdminLogin.Google, "user-1", "");
        app.P.Admins.AddMember(app.P.A, user, "owner");
        await SignIn(app);
        var platform = app.Jar[$"app.{Base}"]["__Host-noren_platform"];
        // platform の控えは店の控えにならない
        Assert.IsNull(app.P.Admins.Find(platform, app.P.A));
        app.Jar[$"a.{Base}"] = new() { ["__Host-noren_session"] = platform };
        using var admin = await app.Get($"https://a.{Base}/admin", r => r.Headers.Accept.ParseAdd("text/html"));
        Assert.AreEqual(302, (int)admin.StatusCode);
        // 店の控えは app. で通らない
        var shopSession = app.P.Admins.CreateSession(app.P.A, user)!;
        Assert.IsNull(app.P.Shops.Platform.Find(shopSession));
        // platform の券は店の /login/complete で、店の券は app. の /login/complete で通らない
        var platformTicket = await ToPlatformTicket(app);
        var handoff = app.Jar[$"app.{Base}"]["__Host-noren_handoff"];
        app.Jar[$"a.{Base}"] = new() { ["__Host-noren_handoff"] = handoff };
        using var onShop = await app.Complete($"https://a.{Base}/login/complete{new Uri(platformTicket).Query}");
        Assert.AreEqual(403, (int)onShop.StatusCode);
        var shopTicket = await app.ToTicket();
        app.Jar[$"app.{Base}"] = new() { ["__Host-noren_handoff"] = app.Jar[$"a.{Base}"]["__Host-noren_handoff"] };
        using var onApp = await app.Complete($"{App}/login/complete{new Uri(shopTicket).Query}");
        Assert.AreEqual(403, (int)onApp.StatusCode);
        Assert.IsFalse(app.Jar[$"app.{Base}"].ContainsKey("__Host-noren_platform"));
    }

    [TestMethod]
    public async Task appのHostは画面と口だけで_他所からのPOSTは403()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        await SignIn(app);
        foreach (var path in new[] { "/admin", "/invite?t=x", "/oidc/google", "/me", "/shop" })
        {
            using var res = await app.Get($"{App}{path}");
            Assert.AreEqual(404, (int)res.StatusCode);
        }
        // 店の origin から・Origin: null・Origin も Sec-Fetch-Site も無いものは 403
        foreach (var origin in new[] { $"https://a.{Base}", "null" })
        {
            using var cross = await Post(app, $"{App}/shop", [new("slug", "d")], origin);
            Assert.AreEqual(403, (int)cross.StatusCode);
        }
        using var bare = await Post(app, $"{App}/shop", [new("slug", "d")], origin: null);
        Assert.AreEqual(403, (int)bare.StatusCode);
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM shop WHERE slug = 'd'"));
        // 券を受ける口は、画像や fetch からは 403
        using var image = await app.Get($"{App}/login/complete?t=x", r => r.Headers.Add("Sec-Fetch-Dest", "image"));
        Assert.AreEqual(403, (int)image.StatusCode);
        // 応答のクッキーはみな __Host- で Secure・枠の禁止も付く
        using var start = await Post(app, $"{App}/login/start", [new("provider", AdminLogin.Google)]);
        foreach (var c in start.Headers.GetValues("Set-Cookie"))
        {
            Assert.StartsWith("__Host-", c);
            Assert.Contains("secure", c.ToLowerInvariant());
        }
        Assert.AreEqual("DENY", start.Headers.GetValues("X-Frame-Options").Single());
        // /api/health は Host に依らず入口が答える (app. の枝は通らない)
        using var health = await app.Get($"{App}/api/health");
        Assert.AreEqual(200, (int)health.StatusCode);
    }

    // ---- 新しい店と最初の owner の招待 ----

    [TestMethod]
    public async Task 使えないslugは断り何も書かない()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        await SignIn(app);
        // a と b にはメンバーがいる (メンバーのいる店の slug では招待を出し直さない)
        foreach (var (shop, sub) in new[] { (app.P.A, "owner-a"), (app.P.B, "owner-b") })
            app.P.Admins.AddMember(shop, app.P.Admins.SignedIn(AdminLogin.Google, sub, ""), "owner");
        app.P.Shops.Rename(app.P.B, "b2");
        var shops = app.P.Scalar("SELECT COUNT(*) FROM shop");
        // 使った slug (今のもの・古いもの)・予約語・形の違うもの
        foreach (var slug in new[] { "a", "b", "b2", "app", "auth", "xn--abc", "A", "-a", "" })
        {
            using var res = await Post(app, $"{App}/shop", [new("slug", slug)]);
            Assert.AreEqual(400, (int)res.StatusCode);
        }
        Assert.AreEqual(shops, app.P.Scalar("SELECT COUNT(*) FROM shop"));
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM invite"));
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM audit"));
    }

    [TestMethod]
    public async Task 誰もいない店のslugでもう一度押すと招待を出し直し_古いリンクは使えない()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        await SignIn(app);
        var first = await NewShop(app, "d");
        var second = await NewShop(app, "d");
        // 作ったときは出し直しの文を出さない
        using (var fresh = await Post(app, $"{App}/shop", [new("slug", "f")]))
            Assert.DoesNotContain("前のリンクは使えなくなりました", await fresh.Content.ReadAsStringAsync());
        // 出し直したときは、別の人の店のリンクを消したと気づけるよう文を出す
        using (var reissued = await Post(app, $"{App}/shop", [new("slug", "f")]))
            Assert.Contains("前のリンクは使えなくなりました", await reissued.Content.ReadAsStringAsync());
        Assert.AreNotEqual(first, second);
        Assert.AreEqual(1, app.P.Scalar("SELECT COUNT(*) FROM shop WHERE slug = 'd'"));
        var dId = app.P.Shops.Find($"d.{Base}", "/").Shop!.Id;
        Assert.IsNull(app.P.Admins.LiveInvite(first, dId));
        Assert.IsNotNull(app.P.Admins.LiveInvite(second, dId));
        Assert.AreEqual(2, app.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'platform.invite'"));
        // 期限が切れても出し直せる
        app.P.Exec("UPDATE invite SET expiresAt = createdAt - 1");
        var third = await NewShop(app, "d");
        Assert.IsNotNull(app.P.Admins.LiveInvite(third, dId));
        // owner が入ったあとは出し直さない
        using var done = await Accept(app, "d", third, AdminLogin.Google);
        Assert.AreEqual(302, (int)done.StatusCode);
        using var again = await Post(app, $"{App}/shop", [new("slug", "d")]);
        Assert.AreEqual(400, (int)again.StatusCode);
        Assert.AreEqual(0, app.P.Scalar($"SELECT COUNT(*) FROM invite WHERE shopId = '{dId}'"));
    }

    [TestMethod]
    public async Task 店を作ると最初のownerの招待で受けた人がすぐownerになり_招待は1回きり()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        await SignIn(app);
        var invite = await NewShop(app, "d");
        Assert.AreEqual(1, app.P.Scalar("SELECT COUNT(*) FROM shop WHERE slug = 'd'"));
        Assert.AreEqual(1, app.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'platform.shop'"));
        // DB にはハッシュだけ
        Assert.AreEqual(0, app.P.Scalar($"SELECT COUNT(*) FROM invite WHERE tokenHash = '{invite}'"));
        // 別の人 (Microsoft) が受けるとすぐ owner
        using var done = await Accept(app, "d", invite, AdminLogin.Microsoft);
        Assert.AreEqual(302, (int)done.StatusCode);
        Assert.AreEqual("/admin", done.Headers.Location!.ToString());
        Assert.AreEqual(1, app.P.Scalar(
            $"SELECT COUNT(*) FROM member m JOIN admin_user u ON u.id = m.userId JOIN shop s ON s.id = m.shopId WHERE s.slug = 'd' AND m.role = 'owner' AND u.provider = 'microsoft'"));
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM invite"));
        Assert.AreEqual(1, app.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'invite.join'"));
        // 2 度目 (別の人) は使えない
        app.Idp.Claims = c => c["sub"] = "intruder";
        app.Jar.Remove($"d.{Base}");
        using var startAgain = await Post(app, $"https://d.{Base}/invite/start", [new("t", invite), new("provider", AdminLogin.Google)], $"https://d.{Base}");
        using var authAgain = await app.Get(startAgain.Headers.Location!.ToString());
        Assert.AreEqual(400, (int)authAgain.StatusCode);
        Assert.AreEqual(1, app.P.Scalar("SELECT COUNT(*) FROM member m JOIN shop s ON s.id = m.shopId WHERE s.slug = 'd'"));
    }

    [TestMethod]
    public async Task 最初のownerの招待はメンバーのいる店では使えず_7日で切れ_店のownerは宛先の無い招待を作れない()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        await SignIn(app);
        var invite = await NewShop(app, "d");
        var dId = app.P.Shops.Find($"d.{Base}", "/").Shop!.Id;
        // 誰かが先にメンバーになっていれば (足し方はテストだけ)、招待は使えず owner は増えない
        var first = app.P.Admins.SignedIn(AdminLogin.Google, "first", "");
        app.P.Admins.AddMember(dId, first, "owner");
        app.Idp.Claims = c => c["sub"] = "late";
        using var refused = await Accept(app, "d", invite, AdminLogin.Google);
        Assert.AreEqual(403, (int)refused.StatusCode);
        Assert.Contains("この招待は使えません", await refused.Content.ReadAsStringAsync());
        Assert.AreEqual(1, app.P.Scalar($"SELECT COUNT(*) FROM member WHERE shopId = '{dId}'"));

        // 7 日で切れる
        var other = await NewShop(app, "e");
        app.P.Exec($"UPDATE invite SET expiresAt = createdAt - 1");
        var eId = app.P.Shops.Find($"e.{Base}", "/").Shop!.Id;
        Assert.IsNull(app.P.Admins.LiveInvite(other, eId));

        // 店の owner は宛先の無い招待を作れない
        var token = app.P.Admins.CreateSession(dId, first);
        Assert.AreEqual(Admins.Outcome.Invalid, app.P.Admins.CreateInvite(token, dId, "", "owner").Outcome);
    }
}

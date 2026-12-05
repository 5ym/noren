using Noren.Data;
using Noren.Services;

namespace Noren.Tests;

/// <summary>saas のプラットフォームの管理者・app. の画面・最初の owner の招待 (docs/saas.md の「PR 12b」)</summary>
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
        await Assert.That((int)start.StatusCode).IsEqualTo(303);
        var auth = start.Headers.Location!.ToString();
        await Assert.That(auth).StartsWith($"https://auth.{Base}/start?platform=1&");
        using var challenge = await app.Get(auth);
        await Assert.That((int)challenge.StatusCode).IsEqualTo(302);
        using var authorize = await app.Get(challenge.Headers.Location!.ToString());
        using var callback = await app.Get(authorize.Headers.Location!.ToString());
        await Assert.That((int)callback.StatusCode).IsEqualTo(302);
        var complete = callback.Headers.Location!.ToString();
        await Assert.That(complete).StartsWith($"{App}/login/complete?t=");
        return complete;
    }

    static async Task SignIn(AdminLoginTests.App app)
    {
        using var done = await app.Complete(await ToPlatformTicket(app));
        await Assert.That((int)done.StatusCode).IsEqualTo(303);
        await Assert.That(app.Jar[$"app.{Base}"].ContainsKey("__Host-noren_platform")).IsTrue();
    }

    static async Task<string> NewShop(AdminLoginTests.App app, string slug)
    {
        using var res = await Post(app, $"{App}/shop", [new("slug", slug)]);
        await Assert.That((int)res.StatusCode).IsEqualTo(200);
        var html = await res.Content.ReadAsStringAsync();
        var start = html.IndexOf($"https://{slug}.{Base}/invite?t=", StringComparison.Ordinal);
        await Assert.That(start).IsGreaterThanOrEqualTo(0);
        var end = html.IndexOf('"', start);
        return new Uri(html[start..end]).Query["?t=".Length..];
    }

    /// <summary>店の招待の確認の画面のボタンから IdP を回って店の /login/complete まで</summary>
    static async Task<HttpResponseMessage> Accept(AdminLoginTests.App app, string shop, string invite, string provider)
    {
        using var start = await Post(app, $"https://{shop}.{Base}/invite/start", [new("t", invite), new("provider", provider)], $"https://{shop}.{Base}");
        await Assert.That((int)start.StatusCode).IsEqualTo(303);
        using var challenge = await app.Get(start.Headers.Location!.ToString());
        await Assert.That((int)challenge.StatusCode).IsEqualTo(302);
        using var authorize = await app.Get(challenge.Headers.Location!.ToString());
        using var callback = await app.Get(authorize.Headers.Location!.ToString());
        await Assert.That((int)callback.StatusCode).IsEqualTo(302);
        return await app.Complete(callback.Headers.Location!.ToString());
    }

    // ---- 設定 ----

    [Test]
    public async Task PLATFORM_ADMINSの形()
    {
        await Assert.That(Platform.ParseAdmins(null).Count).IsEqualTo(0);
        await Assert.That(Platform.ParseAdmins(" ").Count).IsEqualTo(0);
        var set = Platform.ParseAdmins("google:abc, microsoft:t-1:o-1");
        await Assert.That(set.Contains("google:abc")).IsTrue();
        await Assert.That(set.Contains("microsoft:t-1:o-1")).IsTrue();
        foreach (var bad in new[] { "abc", "github:abc", "google:", "google:a b", "google:abc,", "Google:abc", "google:a:b", "microsoft:abc", "microsoft:t:", "microsoft:t:o:x" })
            await Assert.That(() => Platform.ParseAdmins(bad)).Throws<InvalidOperationException>();
        // 起動の設定からも
        await Assert.That(() => SaasConfig.From(n => n switch
        {
            "NOREN_MODE" => "saas",
            "SAAS_BASE_DOMAIN" => Base,
            "PLATFORM_ADMINS" => "github:abc",
            var other => SaasTests.MailEnv(other),
        })).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task PLATFORM_ADMINSが空なら誰も入れず_403に自分の鍵が出る()
    {
        await using var app = await AdminLoginTests.App.Start();
        using var home = await app.Get($"{App}/");
        await Assert.That((int)home.StatusCode).IsEqualTo(200);
        using var done = await app.Complete(await ToPlatformTicket(app));
        await Assert.That((int)done.StatusCode).IsEqualTo(403);
        await Assert.That(await done.Content.ReadAsStringAsync()).Contains("PLATFORM_ADMINS に google:user-1 を入れて");
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM session WHERE kind = 'platform'")).IsEqualTo(0);
        // 券や bind の外れでは鍵を出さない
        using var bad = await app.Complete($"{App}/login/complete?t=nope");
        await Assert.That(await bad.Content.ReadAsStringAsync()).DoesNotContain("google:");
    }

    // ---- ログインと控え ----

    [Test]
    public async Task プラットフォームの管理者はappに入れて_券は2度使えない()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        using var before = await app.Get($"{App}/");
        await Assert.That(await before.Content.ReadAsStringAsync()).DoesNotContain("新しい店");
        var complete = await ToPlatformTicket(app);
        using var done = await app.Complete(complete);
        await Assert.That((int)done.StatusCode).IsEqualTo(303);
        await Assert.That(app.Jar[$"app.{Base}"].ContainsKey("__Host-noren_platform")).IsTrue();
        await Assert.That(app.Jar[$"app.{Base}"].ContainsKey("__Host-noren_handoff")).IsFalse();
        using var home = await app.Get($"{App}/");
        await Assert.That(await home.Content.ReadAsStringAsync()).Contains("新しい店");
        // 使った券をもう一度
        app.Jar[$"app.{Base}"].Remove("__Host-noren_platform");
        using var again = await app.Complete(complete);
        await Assert.That((int)again.StatusCode).IsEqualTo(403);
        await Assert.That(app.Jar[$"app.{Base}"].ContainsKey("__Host-noren_platform")).IsFalse();
    }

    [Test]
    public async Task PLATFORM_ADMINSにいない人は403で控えを作らない()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: "google:someone-else");
        using var done = await app.Complete(await ToPlatformTicket(app));
        await Assert.That((int)done.StatusCode).IsEqualTo(403);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM session WHERE kind = 'platform'")).IsEqualTo(0);
        using var shop = await Post(app, $"{App}/shop", [new("slug", "d")]);
        await Assert.That((int)shop.StatusCode).IsEqualTo(403);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM shop WHERE slug = 'd'")).IsEqualTo(0);
    }

    [Test]
    public async Task 控えは12時間で切れ_PLATFORM_ADMINSから外すと次から通らない()
    {
        using var p = new AdminLoginTests.Platform(Admin);
        var user = p.Admins.SignedIn(AdminLogin.Google, "user-1", "運営");
        var bind = Rand.Token();
        var token = p.Shops.Platform.SignIn(p.Shops.Platform.IssueTicket(Sessions.Hash(bind), user), bind).Token!;
        await Assert.That(p.Shops.Platform.Find(token)).IsEqualTo("運営");
        // 外した設定で同じ DB を開く (起動し直し)
        var removed = new Platform(new Db(p.Config.ControlPath, Migrations.Control), Platform.ParseAdmins("google:other"));
        await Assert.That(removed.Find(token)).IsNull();
        await Assert.That(removed.NewShop(token, "d", s => s).Outcome).IsEqualTo(Platform.Outcome.Forbidden);
        // 12 時間
        p.Exec($"UPDATE session SET createdAt = createdAt - {12 * Hour + 1} WHERE kind = 'platform'");
        await Assert.That(p.Shops.Platform.Find(token)).IsNull();
        await Assert.That(p.Shops.Platform.NewShop(token, "d", s => s).Outcome).IsEqualTo(Platform.Outcome.Forbidden);
        await Assert.That(p.Scalar("SELECT COUNT(*) FROM shop WHERE slug = 'd'")).IsEqualTo(0);
    }

    [Test]
    public async Task 券は別のbind_bind無しで通らない()
    {
        using var p = new AdminLoginTests.Platform(Admin);
        var user = p.Admins.SignedIn(AdminLogin.Google, "user-1", "運営");
        var bind = Rand.Token();
        var ticket = p.Shops.Platform.IssueTicket(Sessions.Hash(bind), user);
        await Assert.That(p.Shops.Platform.SignIn(ticket, Rand.Token())).IsEqualTo(new Platform.SignInResult(null, null));
        // 外れた券も消える
        await Assert.That(p.Shops.Platform.SignIn(ticket, bind)).IsEqualTo(new Platform.SignInResult(null, null));
        await Assert.That(p.Shops.Platform.SignIn(p.Shops.Platform.IssueTicket(Sessions.Hash(bind), user), null).Token).IsNull();
    }

    // ---- 店との境目 ----

    [Test]
    public async Task platformの券と控えは店で_店の券と控えはappで通らない()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        // 店 a の owner でもある
        var user = app.P.Admins.SignedIn(AdminLogin.Google, "user-1", "");
        app.P.Admins.AddMember(app.P.A, user, "owner");
        await SignIn(app);
        var platform = app.Jar[$"app.{Base}"]["__Host-noren_platform"];
        // platform の控えは店の控えにならない
        await Assert.That(app.P.Admins.Find(platform, app.P.A)).IsNull();
        app.Jar[$"a.{Base}"] = new() { ["__Host-noren_session"] = platform };
        using var admin = await app.Get($"https://a.{Base}/admin", r => r.Headers.Accept.ParseAdd("text/html"));
        await Assert.That((int)admin.StatusCode).IsEqualTo(302);
        // 店の控えは app. で通らない
        var shopSession = app.P.Admins.CreateSession(app.P.A, user)!;
        await Assert.That(app.P.Shops.Platform.Find(shopSession)).IsNull();
        // platform の券は店の /login/complete で、店の券は app. の /login/complete で通らない
        var platformTicket = await ToPlatformTicket(app);
        var handoff = app.Jar[$"app.{Base}"]["__Host-noren_handoff"];
        app.Jar[$"a.{Base}"] = new() { ["__Host-noren_handoff"] = handoff };
        using var onShop = await app.Complete($"https://a.{Base}/login/complete{new Uri(platformTicket).Query}");
        await Assert.That((int)onShop.StatusCode).IsEqualTo(403);
        var shopTicket = await app.ToTicket();
        app.Jar[$"app.{Base}"] = new() { ["__Host-noren_handoff"] = app.Jar[$"a.{Base}"]["__Host-noren_handoff"] };
        using var onApp = await app.Complete($"{App}/login/complete{new Uri(shopTicket).Query}");
        await Assert.That((int)onApp.StatusCode).IsEqualTo(403);
        await Assert.That(app.Jar[$"app.{Base}"].ContainsKey("__Host-noren_platform")).IsFalse();
    }

    [Test]
    public async Task appのHostは画面と口だけで_他所からのPOSTは403()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        await SignIn(app);
        foreach (var path in new[] { "/admin", "/invite?t=x", "/oidc/google", "/me", "/shop" })
        {
            using var res = await app.Get($"{App}{path}");
            await Assert.That((int)res.StatusCode).IsEqualTo(404);
        }
        // 店の origin から・Origin: null・Origin も Sec-Fetch-Site も無いものは 403
        foreach (var origin in new[] { $"https://a.{Base}", "null" })
        {
            using var cross = await Post(app, $"{App}/shop", [new("slug", "d")], origin);
            await Assert.That((int)cross.StatusCode).IsEqualTo(403);
        }
        using var bare = await Post(app, $"{App}/shop", [new("slug", "d")], origin: null);
        await Assert.That((int)bare.StatusCode).IsEqualTo(403);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM shop WHERE slug = 'd'")).IsEqualTo(0);
        // 券を受ける口は、画像や fetch からは 403
        using var image = await app.Get($"{App}/login/complete?t=x", r => r.Headers.Add("Sec-Fetch-Dest", "image"));
        await Assert.That((int)image.StatusCode).IsEqualTo(403);
        // 応答のクッキーはみな __Host- で Secure・枠の禁止も付く
        using var start = await Post(app, $"{App}/login/start", [new("provider", AdminLogin.Google)]);
        foreach (var c in start.Headers.GetValues("Set-Cookie"))
        {
            await Assert.That(c).StartsWith("__Host-");
            await Assert.That(c.ToLowerInvariant()).Contains("secure");
        }
        await Assert.That(start.Headers.GetValues("X-Frame-Options").Single()).IsEqualTo("DENY");
        // /api/health は Host に依らず入口が答える (app. の枝は通らない)
        using var health = await app.Get($"{App}/api/health");
        await Assert.That((int)health.StatusCode).IsEqualTo(200);
    }

    // ---- 新しい店と最初の owner の招待 ----

    [Test]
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
            await Assert.That((int)res.StatusCode).IsEqualTo(400);
        }
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM shop")).IsEqualTo(shops);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM invite")).IsEqualTo(0);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM audit")).IsEqualTo(0);
    }

    [Test]
    public async Task 誰もいない店のslugでもう一度押すと招待を出し直し_古いリンクは使えない()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        await SignIn(app);
        var first = await NewShop(app, "d");
        var second = await NewShop(app, "d");
        // 作ったときは出し直しの文を出さない
        using (var fresh = await Post(app, $"{App}/shop", [new("slug", "f")]))
            await Assert.That(await fresh.Content.ReadAsStringAsync()).DoesNotContain("前のリンクは使えなくなりました");
        // 出し直したときは、別の人の店のリンクを消したと気づけるよう文を出す
        using (var reissued = await Post(app, $"{App}/shop", [new("slug", "f")]))
            await Assert.That(await reissued.Content.ReadAsStringAsync()).Contains("前のリンクは使えなくなりました");
        await Assert.That(second).IsNotEqualTo(first);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM shop WHERE slug = 'd'")).IsEqualTo(1);
        var dId = app.P.Shops.Find($"d.{Base}", "/").Shop!.Id;
        await Assert.That(app.P.Admins.LiveInvite(first, dId)).IsNull();
        await Assert.That(app.P.Admins.LiveInvite(second, dId)).IsNotNull();
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'platform.invite'")).IsEqualTo(2);
        // 期限が切れても出し直せる
        app.P.Exec("UPDATE invite SET expiresAt = createdAt - 1");
        var third = await NewShop(app, "d");
        await Assert.That(app.P.Admins.LiveInvite(third, dId)).IsNotNull();
        // owner が入ったあとは出し直さない
        using var done = await Accept(app, "d", third, AdminLogin.Google);
        await Assert.That((int)done.StatusCode).IsEqualTo(302);
        using var again = await Post(app, $"{App}/shop", [new("slug", "d")]);
        await Assert.That((int)again.StatusCode).IsEqualTo(400);
        await Assert.That(app.P.Scalar($"SELECT COUNT(*) FROM invite WHERE shopId = '{dId}'")).IsEqualTo(0);
    }

    [Test]
    public async Task 店を作ると最初のownerの招待で受けた人がすぐownerになり_招待は1回きり()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        await SignIn(app);
        var invite = await NewShop(app, "d");
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM shop WHERE slug = 'd'")).IsEqualTo(1);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'platform.shop'")).IsEqualTo(1);
        // DB にはハッシュだけ
        await Assert.That(app.P.Scalar($"SELECT COUNT(*) FROM invite WHERE tokenHash = '{invite}'")).IsEqualTo(0);
        // 別の人 (Microsoft) が受けるとすぐ owner
        using var done = await Accept(app, "d", invite, AdminLogin.Microsoft);
        await Assert.That((int)done.StatusCode).IsEqualTo(302);
        await Assert.That(done.Headers.Location!.ToString()).IsEqualTo("/admin");
        await Assert.That(app.P.Scalar(
            $"SELECT COUNT(*) FROM member m JOIN admin_user u ON u.id = m.userId JOIN shop s ON s.id = m.shopId WHERE s.slug = 'd' AND m.role = 'owner' AND u.provider = 'microsoft'")).IsEqualTo(1);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM invite")).IsEqualTo(0);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'invite.join'")).IsEqualTo(1);
        // 2 度目 (別の人) は使えない
        app.Idp.Claims = c => c["sub"] = "intruder";
        app.Jar.Remove($"d.{Base}");
        using var startAgain = await Post(app, $"https://d.{Base}/invite/start", [new("t", invite), new("provider", AdminLogin.Google)], $"https://d.{Base}");
        using var authAgain = await app.Get(startAgain.Headers.Location!.ToString());
        await Assert.That((int)authAgain.StatusCode).IsEqualTo(400);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM member m JOIN shop s ON s.id = m.shopId WHERE s.slug = 'd'")).IsEqualTo(1);
    }

    [Test]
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
        await Assert.That((int)refused.StatusCode).IsEqualTo(403);
        await Assert.That(await refused.Content.ReadAsStringAsync()).Contains("この招待は使えません");
        await Assert.That(app.P.Scalar($"SELECT COUNT(*) FROM member WHERE shopId = '{dId}'")).IsEqualTo(1);

        // 7 日で切れる
        var other = await NewShop(app, "e");
        app.P.Exec($"UPDATE invite SET expiresAt = createdAt - 1");
        var eId = app.P.Shops.Find($"e.{Base}", "/").Shop!.Id;
        await Assert.That(app.P.Admins.LiveInvite(other, eId)).IsNull();

        // 店の owner は宛先の無い招待を作れない
        var token = app.P.Admins.CreateSession(dId, first);
        await Assert.That(app.P.Admins.CreateInvite(token, dId, "", "owner").Outcome).IsEqualTo(Admins.Outcome.Invalid);
    }
}

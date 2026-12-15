using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Noren.Data;
using Noren.Services;

namespace Noren.Tests;

/// <summary>店を止める・報告と問い合わせ (docs/saas.md の「PR 17a」)</summary>
[TestClass]
public class PauseReportTests
{
    const string Base = "shop.test";
    const string App = $"https://app.{Base}";
    const string Auth = $"https://auth.{Base}";
    const string Admin = "google:user-1";

    static Task<HttpResponseMessage> Post(AdminLoginTests.App app, string url, params (string, string)[] form) =>
        app.Send(HttpMethod.Post, url, r =>
        {
            r.Headers.Add("Origin", new Uri(url).GetLeftPart(UriPartial.Authority));
            r.Content = new FormUrlEncodedContent(form.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2)));
        });

    /// <summary>app. にプラットフォームの管理者でログインする</summary>
    static async Task SignIn(AdminLoginTests.App app)
    {
        using var start = await Post(app, $"{App}/login/start", ("provider", AdminLogin.Google));
        using var challenge = await app.Get(start.Headers.Location!.ToString());
        using var authorize = await app.Get(challenge.Headers.Location!.ToString());
        using var callback = await app.Get(authorize.Headers.Location!.ToString());
        using var done = await app.Complete(callback.Headers.Location!.ToString());
        Assert.AreEqual(303, (int)done.StatusCode);
    }

    static long Paused(AdminLoginTests.App app, string id) => app.P.Scalar($"SELECT count(*) FROM shop WHERE id = '{id}' AND pausedAt IS NOT NULL");

    // ---- 止める・戻す ----

    [TestMethod]
    public async Task 止める戻すはプラットフォームの管理者だけで_今のslugだけ_記録に残る()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        using (var anonymous = await Post(app, $"{App}/shop/pause", ("slug", "a")))
            Assert.AreEqual(403, (int)anonymous.StatusCode);
        Assert.AreEqual(0, Paused(app, app.P.A));

        await SignIn(app);
        using (var pause = await Post(app, $"{App}/shop/pause", ("slug", "a")))
        {
            Assert.AreEqual(200, (int)pause.StatusCode);
            Assert.Contains("a を止めました", await pause.Content.ReadAsStringAsync());
        }
        Assert.AreEqual(1, Paused(app, app.P.A));
        Assert.AreEqual(0, Paused(app, app.P.B));
        Assert.AreEqual(1, app.P.Scalar($"SELECT count(*) FROM audit WHERE action = 'platform.pause' AND shopId = '{app.P.A}'"));

        using (var resume = await Post(app, $"{App}/shop/resume", ("slug", "a")))
            Assert.AreEqual(200, (int)resume.StatusCode);
        Assert.AreEqual(0, Paused(app, app.P.A));
        Assert.AreEqual(1, app.P.Scalar($"SELECT count(*) FROM audit WHERE action = 'platform.resume' AND shopId = '{app.P.A}'"));

        // 古い slug・知らない slug・形の違う slug は断り、何も書かない
        app.P.Shops.Rename(app.P.A, "a2");
        foreach (var slug in new[] { "a", "nope", "A B" })
        {
            using var bad = await Post(app, $"{App}/shop/pause", ("slug", slug));
            Assert.AreEqual(400, (int)bad.StatusCode, slug);
        }
        Assert.AreEqual(0, app.P.Scalar("SELECT count(*) FROM shop WHERE pausedAt IS NOT NULL"));
        Assert.AreEqual(2, app.P.Scalar("SELECT count(*) FROM audit WHERE action LIKE 'platform.%'"));
    }

    // ---- 止めた店の門番 ----

    static async Task<(WebApplication Web, HttpClient Client)> Gate(Shops shops)
    {
        var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddNorenShop(shops);
        var web = b.Build();
        web.UseShop();
        web.UsePauseGate();
        web.MapGet("/{**rest}", () => "open");
        await web.StartAsync();
        return (web, new HttpClient { BaseAddress = new Uri(web.Urls.First()) });
    }

    static async Task<HttpResponseMessage> Get(HttpClient client, string host, string path)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Host = host;
        return await client.SendAsync(req);
    }

    static readonly string[] Stopped = ["/", "/items/x", "/about", "/me", "/me/start", "/products/x/images/01.png", "/not-found", "/adminx"];
    static readonly string[] Open = ["/admin", "/admin/orders", "/ADMIN/settings", "/staff/scan", "/login", "/login/complete", "/login/callback", "/logout", "/invite", "/orders/t", "/dl/t/s/f.zip", "/thanks", "/tokushoho", "/vendor/zxing/reader/zxing_reader.wasm"];

    [TestMethod]
    public async Task 止めた店は公開の画面を503にし_管理とスタッフともうある注文は通す()
    {
        using var p = new AdminLoginTests.Platform(Admin);
        p.Exec($"UPDATE shop SET pausedAt = 1 WHERE id = '{p.A}'");
        var (web, client) = await Gate(p.Shops);
        await using (web)
        using (client)
        {
            foreach (var path in Stopped)
            {
                using var res = await Get(client, $"a.{Base}", path);
                Assert.AreEqual(503, (int)res.StatusCode, path);
                var html = await res.Content.ReadAsStringAsync();
                Assert.Contains("この店は今、止まっています", html);
                // Turnstile が無ければ報告の口は無いので、リンクも出さない
                Assert.DoesNotContain("/buyer/report", html);
            }
            foreach (var path in Open)
            {
                using var res = await Get(client, $"a.{Base}", path);
                Assert.AreEqual(200, (int)res.StatusCode, path);
            }
            // 止めていない店は全部通る
            foreach (var path in Stopped)
            {
                using var res = await Get(client, $"b.{Base}", path);
                Assert.AreEqual(200, (int)res.StatusCode, path);
            }
            // 戻すとすぐ開く (毎回 control を読む)
            p.Exec($"UPDATE shop SET pausedAt = NULL WHERE id = '{p.A}'");
            using var again = await Get(client, $"a.{Base}", "/");
            Assert.AreEqual(200, (int)again.StatusCode);
        }
    }

    // ---- 報告・問い合わせの口 ----

    static Task<HttpResponseMessage> Report(BuyerAuthTests.App app, string shop, string kind = "complaint", string email = "who@example.test", string body = "届きません", string turnstile = "ok-report") =>
        app.Post($"{Auth}/buyer/report", ("shop", shop), ("kind", kind), ("email", email), ("body", body), ("cf-turnstile-response", turnstile));

    static long Rows(BuyerAuthTests.App app) => app.P.Scalar("SELECT count(*) FROM report");

    [TestMethod]
    public async Task 報告はTurnstileが通ったときだけ書き_店の外でログインは要らない()
    {
        await using var app = await BuyerAuthTests.App.Start();
        using (var page = await app.Get($"{Auth}/buyer/report?shop=a"))
        {
            Assert.AreEqual(200, (int)page.StatusCode);
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains($"data-action=\"{TurnstileConfig.ReportAction}\"", html);
            Assert.Contains("売り手の情報の開示の請求", html);
        }
        // ログインの action の答えは通さない
        using (var wrong = await Report(app, "a", turnstile: "ok"))
            Assert.AreEqual(400, (int)wrong.StatusCode);
        using (var bad = await Report(app, "a", turnstile: "ng"))
            Assert.AreEqual(400, (int)bad.StatusCode);
        Assert.AreEqual(0, Rows(app));

        using (var ok = await Report(app, "a", "disclosure", " Who@Example.test ", "<b>住所を</b>"))
        {
            Assert.AreEqual(200, (int)ok.StatusCode);
            Assert.Contains("受け付けました", await ok.Content.ReadAsStringAsync());
        }
        Assert.AreEqual(1, app.P.Scalar($"SELECT count(*) FROM report WHERE shopId = '{app.P.A}' AND kind = 'disclosure' AND email = 'who@example.test' AND body = '<b>住所を</b>'"));
        // 店の控えもメールも作らない
        Assert.AreEqual(0, app.Mail.Sent.Count);
        Assert.AreEqual(0, app.P.Scalar("SELECT count(*) FROM buyer_consent"));
    }

    [TestMethod]
    public async Task 報告の店と欄の確かめ()
    {
        await using var app = await BuyerAuthTests.App.Start();
        // 古い slug でも受け、知らない slug は 404
        app.P.Shops.Rename(app.P.A, "a2");
        using (var old = await Report(app, "a"))
            Assert.AreEqual(200, (int)old.StatusCode);
        using (var unknown = await app.Get($"{Auth}/buyer/report?shop=nope"))
            Assert.AreEqual(404, (int)unknown.StatusCode);
        using (var unknownPost = await Report(app, "nope"))
            Assert.AreEqual(404, (int)unknownPost.StatusCode);
        foreach (var (kind, email, body) in new[]
        {
            ("other", "x@example.test", "本文"),
            ("report", "not-an-address", "本文"),
            ("report", "x@example.test", "   "),
            ("report", "x@example.test", new string('あ', Reports.BodyMax + 1)),
        })
        {
            using var res = await Report(app, "a2", kind, email, body);
            Assert.AreEqual(400, (int)res.StatusCode, kind + email);
        }
        Assert.AreEqual(1, Rows(app));
        // 他所からの POST は断る
        using var cross = await app.Send(HttpMethod.Post, $"{Auth}/buyer/report", r =>
        {
            r.Headers.Add("Origin", $"https://a2.{Base}");
            r.Content = new FormUrlEncodedContent([new("shop", "a2"), new("kind", "report"), new("email", "x@example.test"), new("body", "b"), new("cf-turnstile-response", "ok-report")]);
        });
        Assert.AreEqual(403, (int)cross.StatusCode);
        Assert.AreEqual(1, Rows(app));
    }

    [TestMethod]
    public async Task 同じアドレスは24時間で5件まで()
    {
        await using var app = await BuyerAuthTests.App.Start();
        for (var i = 0; i < Reports.PerEmail; i++)
        {
            using var ok = await Report(app, i % 2 == 0 ? "a" : "b");
            Assert.AreEqual(200, (int)ok.StatusCode);
        }
        using (var over = await Report(app, "a"))
            Assert.AreEqual(429, (int)over.StatusCode);
        using (var other = await Report(app, "a", email: "other@example.test"))
            Assert.AreEqual(200, (int)other.StatusCode);
        Assert.AreEqual(Reports.PerEmail + 1, Rows(app));
    }

    [TestMethod]
    public async Task Turnstileが無ければ報告の口も無い()
    {
        await using var app = await BuyerAuthTests.App.Start(turnstile: false);
        using var page = await app.Get($"{Auth}/buyer/report?shop=a");
        Assert.AreEqual(404, (int)page.StatusCode);
    }

    [TestMethod]
    public void IPごとの上限と_知らせは全体で1時間100通まで()
    {
        using var p = new AdminLoginTests.Platform(Admin);
        var reports = p.Shops.Reports;
        for (var i = 0; i < Reports.PerIp; i++)
            Assert.AreEqual(Reports.Outcome.Ok, reports.Add(p.A, "report", $"u{i}@example.test", "b", "203.0.113.1").Outcome);
        Assert.AreEqual(Reports.Outcome.TooMany, reports.Add(p.A, "report", "z@example.test", "b", "203.0.113.1").Outcome);
        // IP の無い (CLIENT_IP_HEADER の無い) ときは IP で数えない。全体の数で書くのは止めず、知らせだけを止める
        var notified = 0;
        for (var i = 0; i < Reports.NotifyPerHour + 5; i++)
        {
            var (outcome, notify) = reports.Add(p.A, "report", $"n{i}@example.test", "b", null);
            Assert.AreEqual(Reports.Outcome.Ok, outcome);
            if (notify) notified++;
        }
        Assert.AreEqual(Reports.NotifyPerHour - Reports.PerIp, notified);
        Assert.AreEqual(Reports.PerIp + Reports.NotifyPerHour + 5, p.Scalar("SELECT count(*) FROM report"));
    }

    [TestMethod]
    public void 知らせに本文とアドレスは載らない()
    {
        var text = ReportIntake.Notice("disclosure", "a", App);
        Assert.Contains("売り手の情報の開示の請求", text);
        Assert.Contains("a", text);
        Assert.Contains(App, text);
        Assert.DoesNotContain("@", text);
    }

    // ---- app. の一覧 ----

    [TestMethod]
    public async Task appの一覧は新しい順に50件と前へで_値は逃がし_開示の請求には店の表記が出る()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        await SignIn(app);
        var shop = app.P.Shops.ForBackground(app.P.A, "test");
        new Settings(shop.Db).Save(k => k switch
        {
            "name" => "店 A",
            "email" => "shop@example.test",
            "tokushoho.seller" => "売り手の名前",
            "tokushoho.address" => "東京都どこか 1-2-3",
            _ => null,
        });
        var reports = app.P.Shops.Reports;
        reports.Add(app.P.A, "disclosure", "first@example.test", "最初", null);
        for (var i = 0; i < 55; i++) reports.Add(app.P.B, "report", $"u{i}@example.test", $"<script>x{i}</script>", null);
        using var page = await app.Get($"{App}/");
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("x54", html);
        Assert.DoesNotContain("<script>x", html);
        Assert.Contains("&lt;script&gt;x54", html);
        Assert.DoesNotContain("first@example.test", html);
        var before = System.Text.RegularExpressions.Regex.Match(html, @"/\?before=(\d+)").Groups[1].Value;
        using var older = await app.Get($"{App}/?before={before}");
        var html2 = await older.Content.ReadAsStringAsync();
        Assert.Contains("first@example.test", html2);
        Assert.Contains("東京都どこか 1-2-3", html2);
        Assert.Contains("売り手の名前", html2);
        Assert.Contains("shop@example.test", html2);
        Assert.DoesNotContain("x54", html2);
    }

    [TestMethod]
    public void 止めた店の印と報告の口のURL()
    {
        using var p = new AdminLoginTests.Platform(Admin);
        p.Exec($"UPDATE shop SET pausedAt = 1 WHERE id = '{p.A}'");
        Assert.IsTrue(p.Shops.Find($"a.{Base}", "/").Shop!.Paused);
        Assert.IsFalse(p.Shops.Find($"b.{Base}", "/").Shop!.Paused);
        Assert.AreEqual("b", p.Shops.Find($"b.{Base}", "/").Shop!.Slug);
        var services = new ServiceCollection().AddSingleton<IShopResolver>(p.Shops).BuildServiceProvider();
        Assert.IsNull(ReportIntake.Url(services, "b"));
        var withTurnstile = new ServiceCollection().AddSingleton<IShopResolver>(p.Shops)
            .AddSingleton(new Turnstile(new TurnstileConfig("k", "s", "https://verify.test"), new HttpClient(), p.Config.AuthHost, Microsoft.Extensions.Logging.Abstractions.NullLogger<Turnstile>.Instance))
            .BuildServiceProvider();
        Assert.AreEqual($"{Auth}/buyer/report?shop=b", ReportIntake.Url(withTurnstile, "b"));
        Assert.IsNull(ReportIntake.Url(withTurnstile, null));
    }
}

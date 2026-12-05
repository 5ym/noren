using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Noren.Data;
using Noren.Services;

namespace Noren.Tests;

/// <summary>店を止める・報告と問い合わせ (docs/saas.md の「PR 17a」)</summary>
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
        await Assert.That((int)done.StatusCode).IsEqualTo(303);
    }

    static long Paused(AdminLoginTests.App app, string id) => app.P.Scalar($"SELECT count(*) FROM shop WHERE id = '{id}' AND pausedAt IS NOT NULL");

    // ---- 止める・戻す ----

    [Test]
    public async Task 止める戻すはプラットフォームの管理者だけで_今のslugだけ_記録に残る()
    {
        await using var app = await AdminLoginTests.App.Start(platformAdmins: Admin);
        using (var anonymous = await Post(app, $"{App}/shop/pause", ("slug", "a")))
            await Assert.That((int)anonymous.StatusCode).IsEqualTo(403);
        await Assert.That(Paused(app, app.P.A)).IsEqualTo(0);

        await SignIn(app);
        using (var pause = await Post(app, $"{App}/shop/pause", ("slug", "a")))
        {
            await Assert.That((int)pause.StatusCode).IsEqualTo(200);
            await Assert.That(await pause.Content.ReadAsStringAsync()).Contains("a を止めました");
        }
        await Assert.That(Paused(app, app.P.A)).IsEqualTo(1);
        await Assert.That(Paused(app, app.P.B)).IsEqualTo(0);
        await Assert.That(app.P.Scalar($"SELECT count(*) FROM audit WHERE action = 'platform.pause' AND shopId = '{app.P.A}'")).IsEqualTo(1);

        using (var resume = await Post(app, $"{App}/shop/resume", ("slug", "a")))
            await Assert.That((int)resume.StatusCode).IsEqualTo(200);
        await Assert.That(Paused(app, app.P.A)).IsEqualTo(0);
        await Assert.That(app.P.Scalar($"SELECT count(*) FROM audit WHERE action = 'platform.resume' AND shopId = '{app.P.A}'")).IsEqualTo(1);

        // 古い slug・知らない slug・形の違う slug は断り、何も書かない
        app.P.Shops.Rename(app.P.A, "a2");
        foreach (var slug in new[] { "a", "nope", "A B" })
        {
            using var bad = await Post(app, $"{App}/shop/pause", ("slug", slug));
            await Assert.That((int)bad.StatusCode).IsEqualTo(400).Because(slug);
        }
        await Assert.That(app.P.Scalar("SELECT count(*) FROM shop WHERE pausedAt IS NOT NULL")).IsEqualTo(0);
        await Assert.That(app.P.Scalar("SELECT count(*) FROM audit WHERE action LIKE 'platform.%'")).IsEqualTo(2);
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

    [Test]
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
                await Assert.That((int)res.StatusCode).IsEqualTo(503).Because(path);
                var html = await res.Content.ReadAsStringAsync();
                await Assert.That(html).Contains("この店は今、止まっています");
                // Turnstile が無ければ報告の口は無いので、リンクも出さない
                await Assert.That(html).DoesNotContain("/buyer/report");
            }
            foreach (var path in Open)
            {
                using var res = await Get(client, $"a.{Base}", path);
                await Assert.That((int)res.StatusCode).IsEqualTo(200).Because(path);
            }
            // 止めていない店は全部通る
            foreach (var path in Stopped)
            {
                using var res = await Get(client, $"b.{Base}", path);
                await Assert.That((int)res.StatusCode).IsEqualTo(200).Because(path);
            }
            // 戻すとすぐ開く (毎回 control を読む)
            p.Exec($"UPDATE shop SET pausedAt = NULL WHERE id = '{p.A}'");
            using var again = await Get(client, $"a.{Base}", "/");
            await Assert.That((int)again.StatusCode).IsEqualTo(200);
        }
    }

    // ---- 報告・問い合わせの口 ----

    static Task<HttpResponseMessage> Report(BuyerAuthTests.App app, string shop, string kind = "complaint", string email = "who@example.test", string body = "届きません", string turnstile = "ok-report") =>
        app.Post($"{Auth}/buyer/report", ("shop", shop), ("kind", kind), ("email", email), ("body", body), ("cf-turnstile-response", turnstile));

    static long Rows(BuyerAuthTests.App app) => app.P.Scalar("SELECT count(*) FROM report");

    [Test]
    public async Task 報告はTurnstileが通ったときだけ書き_店の外でログインは要らない()
    {
        await using var app = await BuyerAuthTests.App.Start();
        using (var page = await app.Get($"{Auth}/buyer/report?shop=a"))
        {
            await Assert.That((int)page.StatusCode).IsEqualTo(200);
            var html = await page.Content.ReadAsStringAsync();
            await Assert.That(html).Contains($"data-action=\"{TurnstileConfig.ReportAction}\"");
            await Assert.That(html).Contains("売り手の情報の開示の請求");
        }
        // ログインの action の答えは通さない
        using (var wrong = await Report(app, "a", turnstile: "ok"))
            await Assert.That((int)wrong.StatusCode).IsEqualTo(400);
        using (var bad = await Report(app, "a", turnstile: "ng"))
            await Assert.That((int)bad.StatusCode).IsEqualTo(400);
        await Assert.That(Rows(app)).IsEqualTo(0);

        using (var ok = await Report(app, "a", "disclosure", " Who@Example.test ", "<b>住所を</b>"))
        {
            await Assert.That((int)ok.StatusCode).IsEqualTo(200);
            await Assert.That(await ok.Content.ReadAsStringAsync()).Contains("受け付けました");
        }
        await Assert.That(app.P.Scalar($"SELECT count(*) FROM report WHERE shopId = '{app.P.A}' AND kind = 'disclosure' AND email = 'who@example.test' AND body = '<b>住所を</b>'")).IsEqualTo(1);
        // 店の控えもメールも作らない
        await Assert.That(app.Mail.Sent.Count).IsEqualTo(0);
        await Assert.That(app.P.Scalar("SELECT count(*) FROM buyer_consent")).IsEqualTo(0);
    }

    [Test]
    public async Task 報告の店と欄の確かめ()
    {
        await using var app = await BuyerAuthTests.App.Start();
        // 古い slug でも受け、知らない slug は 404
        app.P.Shops.Rename(app.P.A, "a2");
        using (var old = await Report(app, "a"))
            await Assert.That((int)old.StatusCode).IsEqualTo(200);
        using (var unknown = await app.Get($"{Auth}/buyer/report?shop=nope"))
            await Assert.That((int)unknown.StatusCode).IsEqualTo(404);
        using (var unknownPost = await Report(app, "nope"))
            await Assert.That((int)unknownPost.StatusCode).IsEqualTo(404);
        foreach (var (kind, email, body) in new[]
        {
            ("other", "x@example.test", "本文"),
            ("report", "not-an-address", "本文"),
            ("report", "x@example.test", "   "),
            ("report", "x@example.test", new string('あ', Reports.BodyMax + 1)),
        })
        {
            using var res = await Report(app, "a2", kind, email, body);
            await Assert.That((int)res.StatusCode).IsEqualTo(400).Because(kind + email);
        }
        await Assert.That(Rows(app)).IsEqualTo(1);
        // 他所からの POST は断る
        using var cross = await app.Send(HttpMethod.Post, $"{Auth}/buyer/report", r =>
        {
            r.Headers.Add("Origin", $"https://a2.{Base}");
            r.Content = new FormUrlEncodedContent([new("shop", "a2"), new("kind", "report"), new("email", "x@example.test"), new("body", "b"), new("cf-turnstile-response", "ok-report")]);
        });
        await Assert.That((int)cross.StatusCode).IsEqualTo(403);
        await Assert.That(Rows(app)).IsEqualTo(1);
    }

    [Test]
    public async Task 同じアドレスは24時間で5件まで()
    {
        await using var app = await BuyerAuthTests.App.Start();
        for (var i = 0; i < Reports.PerEmail; i++)
        {
            using var ok = await Report(app, i % 2 == 0 ? "a" : "b");
            await Assert.That((int)ok.StatusCode).IsEqualTo(200);
        }
        using (var over = await Report(app, "a"))
            await Assert.That((int)over.StatusCode).IsEqualTo(429);
        using (var other = await Report(app, "a", email: "other@example.test"))
            await Assert.That((int)other.StatusCode).IsEqualTo(200);
        await Assert.That(Rows(app)).IsEqualTo(Reports.PerEmail + 1);
    }

    [Test]
    public async Task Turnstileが無ければ報告の口も無い()
    {
        await using var app = await BuyerAuthTests.App.Start(turnstile: false);
        using var page = await app.Get($"{Auth}/buyer/report?shop=a");
        await Assert.That((int)page.StatusCode).IsEqualTo(404);
    }

    [Test]
    public async Task IPごとの上限と_知らせは全体で1時間100通まで()
    {
        using var p = new AdminLoginTests.Platform(Admin);
        var reports = p.Shops.Reports;
        for (var i = 0; i < Reports.PerIp; i++)
            await Assert.That(reports.Add(p.A, "report", $"u{i}@example.test", "b", "203.0.113.1").Outcome).IsEqualTo(Reports.Outcome.Ok);
        await Assert.That(reports.Add(p.A, "report", "z@example.test", "b", "203.0.113.1").Outcome).IsEqualTo(Reports.Outcome.TooMany);
        // IP の無い (CLIENT_IP_HEADER の無い) ときは IP で数えない。全体の数で書くのは止めず、知らせだけを止める
        var notified = 0;
        for (var i = 0; i < Reports.NotifyPerHour + 5; i++)
        {
            var (outcome, notify) = reports.Add(p.A, "report", $"n{i}@example.test", "b", null);
            await Assert.That(outcome).IsEqualTo(Reports.Outcome.Ok);
            if (notify) notified++;
        }
        await Assert.That(notified).IsEqualTo(Reports.NotifyPerHour - Reports.PerIp);
        await Assert.That(p.Scalar("SELECT count(*) FROM report")).IsEqualTo(Reports.PerIp + Reports.NotifyPerHour + 5);
    }

    [Test]
    public async Task 知らせに本文とアドレスは載らない()
    {
        var text = ReportIntake.Notice("disclosure", "a", App);
        await Assert.That(text).Contains("売り手の情報の開示の請求");
        await Assert.That(text).Contains("a");
        await Assert.That(text).Contains(App);
        await Assert.That(text).DoesNotContain("@");
    }

    // ---- app. の一覧 ----

    [Test]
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
        await Assert.That(html).Contains("x54");
        await Assert.That(html).DoesNotContain("<script>x");
        await Assert.That(html).Contains("&lt;script&gt;x54");
        await Assert.That(html).DoesNotContain("first@example.test");
        var before = System.Text.RegularExpressions.Regex.Match(html, @"/\?before=(\d+)").Groups[1].Value;
        using var older = await app.Get($"{App}/?before={before}");
        var html2 = await older.Content.ReadAsStringAsync();
        await Assert.That(html2).Contains("first@example.test");
        await Assert.That(html2).Contains("東京都どこか 1-2-3");
        await Assert.That(html2).Contains("売り手の名前");
        await Assert.That(html2).Contains("shop@example.test");
        await Assert.That(html2).DoesNotContain("x54");
    }

    [Test]
    public async Task 止めた店の印と報告の口のURL()
    {
        using var p = new AdminLoginTests.Platform(Admin);
        p.Exec($"UPDATE shop SET pausedAt = 1 WHERE id = '{p.A}'");
        await Assert.That(p.Shops.Find($"a.{Base}", "/").Shop!.Paused).IsTrue();
        await Assert.That(p.Shops.Find($"b.{Base}", "/").Shop!.Paused).IsFalse();
        await Assert.That(p.Shops.Find($"b.{Base}", "/").Shop!.Slug).IsEqualTo("b");
        var services = new ServiceCollection().AddSingleton<IShopResolver>(p.Shops).BuildServiceProvider();
        await Assert.That(ReportIntake.Url(services, "b")).IsNull();
        var withTurnstile = new ServiceCollection().AddSingleton<IShopResolver>(p.Shops)
            .AddSingleton(new Turnstile(new TurnstileConfig("k", "s", "https://verify.test"), new HttpClient(), p.Config.AuthHost, Microsoft.Extensions.Logging.Abstractions.NullLogger<Turnstile>.Instance))
            .BuildServiceProvider();
        await Assert.That(ReportIntake.Url(withTurnstile, "b")).IsEqualTo($"{Auth}/buyer/report?shop=b");
        await Assert.That(ReportIntake.Url(withTurnstile, null)).IsNull();
    }
}

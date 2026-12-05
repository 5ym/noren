using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;
using Noren.Data;
using static Microsoft.Playwright.Assertions;

namespace Noren.E2E;

/// <summary>saas のアプリに前もって入れる店 (docs/saas.md の「PR 8」。app. から作る店は PlatformCreatesShop)</summary>
public static class SaasSeed
{
    public static void Run(SaasConfig config)
    {
        var shops = Shops.Open(config, NullLogger<Shops>.Instance);
        foreach (var (slug, name, product) in new[] { ("a", "店 A", "A だけの商品"), ("b", "店 B", "B だけの商品") })
        {
            var id = shops.Create(slug);
            // 店の連結アカウント (docs/saas.md の「PR 13」。偽の Stripe では登録済み)
            shops.AddStripeAccount(id, $"acct_e2e_{slug}");
            var shop = shops.ForBackground(id, "e2e");
            var products = new Products(shop.Db, shop.ProductsDir);
            products.Create($"only-{slug}", product, "500", null);
            products.SaveFile($"only-{slug}", "data.zip", new MemoryStream("zip"u8.ToArray()), default).GetAwaiter().GetResult();
            products.SaveImage($"only-{slug}", "image/png", 3, new MemoryStream("png"u8.ToArray()), default).GetAwaiter().GetResult();
            // 問い合わせ先は saas のメールの Reply-To になる (docs/saas.md の「PR 16」)
            new Settings(shop.Db).Save(k => Filled(k, name, $"contact-{slug}@example.test"));
            // 無料の申し込み (フォームの改ざん防止のクッキーが saas で通るかを見る)
            products.Create($"free-{slug}", $"{slug.ToUpperInvariant()} の無料の品", "0", null);
            products.SaveFile($"free-{slug}", "data.zip", new MemoryStream("zip"u8.ToArray()), default).GetAwaiter().GetResult();
        }
        // 連結アカウントの無い店 (オーナーが決済の画面から作る。docs/saas.md の「PR 14」)
        var pay = shops.Create("pay");
        var payProducts = new Products(shops.ForBackground(pay, "e2e").Db, shops.ForBackground(pay, "e2e").ProductsDir);
        payProducts.Create("only-pay", "決済の店の品", "500", null);
        payProducts.SaveFile("only-pay", "data.zip", new MemoryStream("zip"u8.ToArray()), default).GetAwaiter().GetResult();
        new Settings(shops.ForBackground(pay, "e2e").Db).Save(k => Filled(k, "決済の店", "contact-pay@example.test"));
        shops.Admins.AddMember(pay, shops.Admins.SignedIn("google", "e2e-admin", ""), "owner");
        // 特商法の表記を埋めていない店 (docs/saas.md の「PR 17b」)。商品はあるが売らない
        var draft = shops.ForBackground(shops.Create("draft"), "e2e");
        new Products(draft.Db, draft.ProductsDir).Create("only-draft", "準備中の店の品", "500", null);
        // 独自ドメインを足す店 (docs/saas.md の「PR 18」)。ほかの店のサブドメインを動かさないよう別の店
        var dom = shops.Create("dom");
        new Settings(shops.ForBackground(dom, "e2e").Db).Save(k => Filled(k, "ドメインの店", "contact-dom@example.test"));
        shops.Admins.AddMember(dom, shops.Admins.SignedIn("google", "e2e-admin", ""), "owner");
        // 名前を替えた店。古い slug は新しい slug へ 301
        shops.Rename(shops.Create("c-old"), "c");
        // 店 a だけのメンバー (偽の IdP の管理者のロールのログインの sub)。招待の画面はまだ無い
        var a = shops.Find($"a.{config.BaseDomain}", "/").Shop!.Id;
        shops.Admins.AddMember(a, shops.Admins.SignedIn("google", "e2e-admin", ""), "owner");
        // 偽の Microsoft の人 (鍵は <tid>:<oid>)
        shops.Admins.AddMember(a, shops.Admins.SignedIn("microsoft", $"{Side.MsTid}:{Side.MsOid}", ""), "admin");
    }

    /// <summary>お店の設定のフォームの値。特商法の表記の必須の欄を全部埋める (docs/saas.md の「PR 17b」)</summary>
    static string? Filled(string key, string name, string email) => key switch
    {
        "name" => name,
        "email" => email,
        "tokushoho.private" => null,
        _ when key.StartsWith("tokushoho.", StringComparison.Ordinal) => $"{name}の{key["tokushoho.".Length..]}",
        _ => null,
    };
}

/// <summary>saas: Host から店を決め、店をまたいで見えない</summary>
[NotInParallel(Serial)]
[RetryOnCi]
public class SaasTests : E2ETest
{
    [Test]
    [DisplayName("saas: 店ごとに自分の商品だけが出て、別の店の商品のページと画像は 404")]
    public async Task ShopsAreSeparate()
    {
        foreach (var (mine, other) in new[] { ("a", "b"), ("b", "a") })
        {
            var origin = AppHost.SaasShop(mine);
            await Page.GotoAsync(origin + "/");
            await Expect(Page.GetByRole(AriaRole.Link, new() { NameRegex = new(mine.ToUpperInvariant() + " だけの商品") })).ToBeVisibleAsync();
            await Expect(Page.GetByText(other.ToUpperInvariant() + " だけの商品")).ToHaveCountAsync(0);
            await Expect(Page.GetByText("見本の")).ToHaveCountAsync(0);
            await Assert.That((await Page.GotoAsync($"{origin}/items/only-{mine}"))!.Status).IsEqualTo(200);
            await Assert.That((await Page.GotoAsync($"{origin}/products/only-{mine}/images/01.png"))!.Status).IsEqualTo(200);
            await Assert.That((await Page.GotoAsync($"{origin}/items/only-{other}"))!.Status).IsEqualTo(404);
            await Assert.That((await Page.GotoAsync($"{origin}/products/only-{other}/images/01.png"))!.Status).IsEqualTo(404);
        }
    }

    [Test]
    [DisplayName("saas: 古い slug は新しい slug へ 301、店にならない Host は 404、店の /me/link は無い")]
    public async Task Hosts()
    {
        // .NET の HttpClient は 127.0.0.1 につなぎ、Host ヘッダを付ける
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri("http://127.0.0.1:4176") };
        async Task<HttpResponseMessage> Get(string host, string path)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Host = host;
            return await http.SendAsync(req);
        }

        using (var moved = await Get($"c-old.{AppHost.SaasBase}", "/items/x?q=1"))
        {
            await Assert.That(moved.StatusCode).IsEqualTo(HttpStatusCode.MovedPermanently);
            await Assert.That(moved.Headers.Location!.OriginalString).IsEqualTo($"{AppHost.SaasShop("c")}/items/x?q=1");
        }
        await Page.GotoAsync($"{AppHost.SaasShop("c-old")}/about");
        await Expect(Page).ToHaveURLAsync($"{AppHost.SaasShop("c")}/about");

        foreach (var host in new[] { $"nobody.{AppHost.SaasBase}", AppHost.SaasBase, $"auth.{AppHost.SaasBase}" })
        {
            using var res = await Get(host, "/");
            await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.NotFound).Because(host);
            using var health = await Get(host, "/api/health");
            await Assert.That(health.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(host);
        }
        // メールのリンクは auth. の /buyer/link (docs/saas.md の「PR 11a」)
        await Assert.That((await Page.GotoAsync(AppHost.SaasShop("a") + "/me/link?t=x"))!.Status).IsEqualTo(404);
    }

    [Test]
    [DisplayName("saas: フォームは __Host- の Secure のクッキーで通り、別の店からの POST は 403、枠に入れさせない")]
    public async Task CookiesAndCsrf()
    {
        var origin = AppHost.SaasShop("a");
        var page = await Page.GotoAsync(origin + "/items/free-a");
        await Assert.That(await page!.HeaderValueAsync("x-frame-options")).IsEqualTo("DENY");
        await Assert.That(await page.HeaderValueAsync("content-security-policy")).IsEqualTo("frame-ancestors 'none'");
        // ログインしていなければ申し込めない (確かめていないアドレスにメールを送らない。docs/saas.md の「PR 16」)
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "ログインして申し込む" })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "申し込む" })).ToHaveCountAsync(0);
        await Assert.That(await page.HeaderValueAsync("cache-control")).Contains("no-store");

        var cookies = await Page.Context.CookiesAsync([origin]);
        await Assert.That(cookies.Count).IsGreaterThan(0);
        foreach (var c in cookies)
        {
            await Assert.That(c.Name).StartsWith("__Host-");
            await Assert.That(c.Secure).IsTrue().Because(c.Name);
        }

        // 兄弟の店のページから送られた POST (同じ site なので Lax のクッキーは付く)
        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:4176") };
        using var req = new HttpRequestMessage(HttpMethod.Post, "/items/free-a") { Content = new FormUrlEncodedContent([new("act", "reserve")]) };
        req.Headers.Host = $"a.{AppHost.SaasBase}";
        req.Headers.Add("Origin", AppHost.SaasShop("b"));
        using var res = await http.SendAsync(req);
        await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
    }
    [Test]
    [DisplayName("saas: 店 a のメンバーは auth. と偽の Google で a の管理画面に入れ、b には入っていない。使った券は 403")]
    public async Task AdminLogin()
    {
        Side.NextRole = "admin";
        var a = AppHost.SaasShop("a");
        await Page.GotoAsync(a + "/admin");
        await Expect(Page).ToHaveURLAsync(new Regex("^" + Regex.Escape(a) + "/login[?]to="));
        string? ticketUrl = null;
        Page.Request += (_, r) =>
        {
            if (r.Url.StartsWith(a + "/login/complete", StringComparison.Ordinal)) ticketUrl = r.Url;
        };
        await Page.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(a + "/admin");
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "管理" })).ToBeVisibleAsync();
        foreach (var c in await Page.Context.CookiesAsync([a]))
            await Assert.That(c.Name).StartsWith("__Host-");

        // 同じブラウザでも b ではログインの画面のまま (a のメンバーだけ)
        var b = AppHost.SaasShop("b");
        await Page.GotoAsync(b + "/admin");
        await Expect(Page).ToHaveURLAsync(new Regex("^" + Regex.Escape(b) + "/login[?]to="));

        // 使った券はもう使えない
        await Assert.That(ticketUrl).IsNotNull();
        await Assert.That((await Page.GotoAsync(ticketUrl!))!.Status).IsEqualTo(403);
    }

    [Test]
    [DisplayName("saas: 店 a のメンバーは偽の Microsoft (common) でも a の管理画面に入れる")]
    public async Task AdminLoginMicrosoft()
    {
        var a = AppHost.SaasShop("a");
        await Page.GotoAsync(a + "/admin");
        await Expect(Page).ToHaveURLAsync(new Regex("^" + Regex.Escape(a) + "/login[?]to="));
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Microsoft でログイン" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(a + "/admin");
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "管理" })).ToBeVisibleAsync();
    }

    [Test]
    [DisplayName("saas: a のオーナーが staff を招待し、別のブラウザの人は承認待ちになり、照合の番号を見て承認すると /staff を開ける")]
    public async Task Invite()
    {
        var a = AppHost.SaasShop("a");
        // オーナー (偽の Google の e2e-admin)
        Side.NextRole = "admin";
        await Page.GotoAsync(a + "/admin");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(a + "/admin");
        await Page.GetByRole(AriaRole.Link, new() { Name = "メンバー" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(a + "/admin/members");
        await Page.GetByLabel("招待する人のメールアドレス").FillAsync("e2e-staff@example.test");
        await Page.GetByRole(AriaRole.Button, new() { Name = "招待を作る" }).ClickAsync();
        await Expect(Page.GetByText("招待を作りました")).ToBeVisibleAsync();
        var link = await Page.GetByLabel("招待のリンク").InputValueAsync();
        await Assert.That(link).StartsWith(a + "/invite?t=");

        // 別のブラウザで招待を受ける (偽の Google の e2e-staff。アドレスは載せない)
        await using var other = await NewContext();
        var guest = await other.NewPageAsync();
        Side.NextRole = "staff";
        try
        {
            await guest.GotoAsync(link);
            await Expect(guest.GetByText("「スタッフ」として招待されています")).ToBeVisibleAsync();
            await guest.GetByRole(AriaRole.Button, new() { Name = "Google でログインして受ける" }).ClickAsync();
            await Expect(guest.GetByText("owner が承認するとログインできます")).ToBeVisibleAsync();
            var code = Regex.Match(await guest.Locator("body").InnerTextAsync(), @"照合の番号: (\d{6})").Groups[1].Value;

            // オーナーの画面にも同じ番号が出る。承認する
            await Page.ReloadAsync();
            await Expect(Page.GetByText($"E2E スタッフ (Google) が受けて承認待ち。照合の番号: {code}")).ToBeVisibleAsync();
            await Page.GetByRole(AriaRole.Button, new() { Name = "承認" }).ClickAsync();
            await Expect(Page.GetByText("承認しました")).ToBeVisibleAsync();

            // その人はログインし直すと /staff を開ける
            await guest.GotoAsync(a + "/staff");
            await guest.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" }).ClickAsync();
            await Expect(guest).ToHaveURLAsync(a + "/staff");
        }
        finally
        {
            Side.NextRole = "admin";
        }

        // 外すとすぐ入れない (次の実行のためにも外す)
        await Page.GetByRole(AriaRole.Button, new() { Name = "E2E スタッフ を外す" }).ClickAsync();
        await Expect(Page.GetByText("外しました")).ToBeVisibleAsync();
        await guest.GotoAsync(a + "/staff");
        await Expect(guest).ToHaveURLAsync(new Regex("^" + Regex.Escape(a) + "/login[?]to="));
    }

    [Test]
    [DisplayName("saas: 買う人は auth. でメールのコードで a に入り、b は確かめてから入る")]
    public async Task BuyerLogin()
    {
        await FakeTurnstile();
        var a = AppHost.SaasShop("a");
        await Page.GotoAsync(a + "/me");
        await Page.GetByRole(AriaRole.Button, new() { Name = "ログイン" }).ClickAsync();
        var auth = $"http://auth.{AppHost.SaasBase}";
        await Expect(Page).ToHaveURLAsync(new Regex("^" + Regex.Escape(auth) + "/buyer[?]"));
        await Expect(Page.GetByText($"a.localhost にログインし")).ToBeVisibleAsync();
        await Page.GetByLabel("メールアドレス").FillAsync("saas-buyer@example.test");
        await Page.GetByRole(AriaRole.Button, new() { Name = "ログインのメールを送る" }).ClickAsync();
        await Expect(Page.GetByText("メールを送りました")).ToBeVisibleAsync();
        await Page.GetByLabel("メールの 6 桁のコード").FillAsync(await AppHost.SaasMailCode());
        await Page.GetByRole(AriaRole.Button, new() { Name = "ログインする" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(a + "/me");
        await Expect(Page.GetByText("saas-buyer@example.test でログインしています")).ToBeVisibleAsync();
        foreach (var c in await Page.Context.CookiesAsync([a, auth]))
        {
            await Assert.That(c.Name).StartsWith("__Host-");
            await Assert.That(c.Secure).IsTrue().Because(c.Name);
        }
        // ログインのメールは送信のサブドメインから (docs/saas.md の「PR 16」)
        var login = Side.Mails().Last(m => m.To.Contains("saas-buyer@example.test"));
        await Assert.That(login.From).IsEqualTo($"noreply@login.{AppHost.SaasMailDomain}");

        // ログインすると申し込め、控えは確かめたアドレスへ、店の名前 (via サービスの名前) から届く。Reply-To は店の問い合わせ先
        await Page.GotoAsync(a + "/items/free-a");
        await Expect(Page.GetByText("控えは saas-buyer@example.test に送ります。")).ToBeVisibleAsync();
        await Page.GetByLabel("お名前").FillAsync("店 A の客");
        await Page.GetByRole(AriaRole.Button, new() { Name = "申し込む" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("^" + Regex.Escape(a) + "/orders/"));
        var copy = Side.Mails().Last(m => m.To.Contains("saas-buyer@example.test"));
        await Assert.That(copy.From).IsEqualTo($"noreply@{AppHost.SaasMailDomain}");
        await Assert.That(copy.Raw).Contains("Reply-To: <contact-a@example.test>");
        await Assert.That(copy.Raw).Contains($"From: =?UTF-8?B?{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("店 A (via Noren E2E)"))}?=");
        // 店への控えは送らない
        await Assert.That(Side.Mails().Any(m => m.To.Contains("contact-a@example.test"))).IsFalse();

        // b は初めての店: 確かめてから入る
        var b = AppHost.SaasShop("b");
        await Page.GotoAsync(b + "/me");
        await Page.GetByRole(AriaRole.Button, new() { Name = "ログイン" }).ClickAsync();
        await Expect(Page.GetByText("saas-buyer@example.test を知らせてログインします")).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "知らせてログインする" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(b + "/me");
        await Expect(Page.GetByText("saas-buyer@example.test でログインしています")).ToBeVisibleAsync();

        // a でログアウトすると、b にも黙って入れない
        await Page.GotoAsync(a + "/me");
        await Page.GetByRole(AriaRole.Button, new() { Name = "ログアウト" }).ClickAsync();
        await Page.GotoAsync(b + "/me");
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "ログイン" })).ToBeVisibleAsync();
    }

    [Test]
    [DisplayName("saas: 買う人は auth. の Microsoft で入ってアドレスをつなぎ、Google の gmail でも入れる")]
    public async Task BuyerLoginIdp()
    {
        await FakeTurnstile();
        var a = AppHost.SaasShop("a");
        await Page.GotoAsync(a + "/me");
        await Page.GetByRole(AriaRole.Button, new() { Name = "ログイン" }).ClickAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Microsoft でログイン" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(a + "/me");
        await Expect(Page.GetByText("Microsoft のアカウント でログインしています")).ToBeVisibleAsync();

        // 10 分のうちは、auth でアドレスをつなげる
        await Page.GetByRole(AriaRole.Button, new() { Name = "メールアドレスをつなぐ" }).ClickAsync();
        await Expect(Page.GetByText("にメールアドレスをつなぎ")).ToBeVisibleAsync();
        await Page.GetByLabel("メールアドレス").FillAsync("saas-ms@example.test");
        await Page.GetByRole(AriaRole.Button, new() { Name = "確認のメールを送る" }).ClickAsync();
        await Expect(Page.GetByText("メールを送りました")).ToBeVisibleAsync();
        await Page.GetByLabel("メールの 6 桁のコード").FillAsync(await AppHost.SaasMailCode("アカウントにこのアドレスをつなぐ"));
        await Page.GetByRole(AriaRole.Button, new() { Name = "つなぐ", Exact = true }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(a + "/me");
        await Expect(Page.GetByText("saas-ms@example.test でログインしています")).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "ログアウト" }).ClickAsync();

        // Google の確かめた gmail はそのアドレスの人
        Side.NextEmail = "saas-google@gmail.com";
        try
        {
            await Page.GetByRole(AriaRole.Button, new() { Name = "ログイン" }).ClickAsync();
            await Page.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" }).ClickAsync();
            await Expect(Page).ToHaveURLAsync(a + "/me");
            await Expect(Page.GetByText("saas-google@gmail.com でログインしています")).ToBeVisibleAsync();
        }
        finally
        {
            Side.NextEmail = null;
        }
    }

    /// <summary>Turnstile のスクリプトは偽物にする (本物の Cloudflare に向けない)。答えは偽の siteverify が通す ok</summary>
    async Task FakeTurnstile(IBrowserContext? context = null)
    {
        await (context ?? Page.Context).RouteAsync("https://challenges.cloudflare.com/**", route => route.FulfillAsync(new()
        {
            ContentType = "text/javascript",
            Body = """
                const fill = () => document.querySelectorAll(".cf-turnstile").forEach((d) => {
                  const i = document.createElement("input");
                  i.type = "hidden";
                  i.name = "cf-turnstile-response";
                  i.value = d.dataset.action === "report" ? "ok-report" : "ok";
                  d.appendChild(i);
                });
                if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", fill); else fill();
                """,
        }));
    }

    [Test]
    [DisplayName("saas: app. のプラットフォームの管理者が店を作り、別のブラウザの人が最初の owner の招待のリンクで owner になる")]
    public async Task PlatformCreatesShop()
    {
        var app = AppHost.SaasShop("app");
        // プラットフォームの管理者 (PLATFORM_ADMINS の google:e2e-admin)
        Side.NextRole = "admin";
        await Page.GotoAsync(app + "/");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(app + "/");
        foreach (var c in await Page.Context.CookiesAsync([app]))
            await Assert.That(c.Name).StartsWith("__Host-");
        // 再実行でも重ならない slug
        var slug = "d" + Guid.NewGuid().ToString("N")[..8];
        await Page.GetByLabel("slug", new() { Exact = true }).FillAsync(slug);
        await Page.GetByRole(AriaRole.Button, new() { Name = "店を作って最初の owner を招く" }).ClickAsync();
        var link = await Page.GetByLabel("招待のリンク").InputValueAsync();
        var shop = AppHost.SaasShop(slug);
        await Assert.That(link).StartsWith(shop + "/invite?t=");

        // 別のブラウザの別の人 (偽の Google の e2e-founder) が受けると、すぐ owner
        await using var other = await NewContext();
        var founder = await other.NewPageAsync();
        Side.NextRole = "founder";
        try
        {
            await founder.GotoAsync(link);
            await Expect(founder.GetByText("の owner として招待されています")).ToBeVisibleAsync();
            await founder.GetByRole(AriaRole.Button, new() { Name = "Google でログインして受ける" }).ClickAsync();
            await Expect(founder).ToHaveURLAsync(shop + "/admin");
            await founder.GotoAsync(shop + "/admin/members");
            await Expect(founder.GetByLabel("招待する人のメールアドレス")).ToBeVisibleAsync();
        }
        finally
        {
            Side.NextRole = "admin";
        }

        // 使ったリンクはもう使えない
        await Page.GotoAsync(link);
        await Expect(Page.GetByText("この招待は使えません")).ToBeVisibleAsync();
    }

    [Test]
    [DisplayName("saas: 店の足元から auth. の口で報告すると app. に出て、店を止めると公開の画面が 503 (注文と表記は開く)、戻すと開く")]
    public async Task ReportAndPause()
    {
        var app = AppHost.SaasShop("app");
        Side.NextRole = "admin";
        await Page.GotoAsync(app + "/");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(app + "/");
        // ほかのテストの店を止めないよう、新しい店で
        var slug = "p" + Guid.NewGuid().ToString("N")[..8];
        await Page.GetByLabel("slug", new() { Exact = true }).FillAsync(slug);
        await Page.GetByRole(AriaRole.Button, new() { Name = "店を作って最初の owner を招く" }).ClickAsync();
        await Expect(Page.GetByLabel("招待のリンク")).ToBeVisibleAsync();
        var shop = AppHost.SaasShop(slug);

        // 買う人 (別のブラウザ) は、ログインせずに店の足元から報告する
        await using var other = await NewContext();
        var buyer = await other.NewPageAsync();
        await FakeTurnstile(other);
        await buyer.GotoAsync(shop + "/");
        await buyer.GetByRole(AriaRole.Link, new() { Name = "この店を報告する・問い合わせ" }).ClickAsync();
        await Expect(buyer).ToHaveURLAsync($"http://auth.{AppHost.SaasBase}/buyer/report?shop={slug}");
        await buyer.GetByLabel("種類").SelectOptionAsync("complaint");
        await buyer.GetByLabel("返事のメールアドレス").FillAsync("reporter@example.test");
        await buyer.GetByLabel("内容").FillAsync("注文の品が届きません");
        await buyer.GetByRole(AriaRole.Button, new() { Name = "送る" }).ClickAsync();
        await Expect(buyer.GetByText("受け付けました")).ToBeVisibleAsync();

        // app. の一覧に出る
        await Page.GotoAsync(app + "/");
        await Expect(Page.GetByText("注文の品が届きません")).ToBeVisibleAsync();
        await Expect(Page.GetByText("reporter@example.test")).ToBeVisibleAsync();

        // 止めると、店のトップは 503。特商法の表記は開き、静的なファイル (CSS) も届く
        await Page.GetByLabel("止める・戻す店の slug").FillAsync(slug);
        await Page.GetByRole(AriaRole.Button, new() { Name = "止める", Exact = true }).ClickAsync();
        await Expect(Page.GetByText($"{slug} を止めました")).ToBeVisibleAsync();
        var top = await buyer.GotoAsync(shop + "/");
        await Assert.That(top!.Status).IsEqualTo(503);
        await Expect(buyer.GetByRole(AriaRole.Heading, new() { Name = "この店は今、止まっています" })).ToBeVisibleAsync();
        await Expect(buyer.GetByRole(AriaRole.Link, new() { Name = "この店について運営に知らせる・問い合わせる" })).ToBeVisibleAsync();
        var law = await buyer.GotoAsync(shop + "/tokushoho");
        await Assert.That(law!.Status).IsEqualTo(200);
        var css = await buyer.EvaluateAsync<int>("async () => (await fetch(document.querySelector('link[rel=stylesheet]').href)).status");
        await Assert.That(css).IsEqualTo(200);

        // 戻すと開く
        await Page.GetByLabel("止める・戻す店の slug").FillAsync(slug);
        await Page.GetByRole(AriaRole.Button, new() { Name = "戻す", Exact = true }).ClickAsync();
        await Expect(Page.GetByText($"{slug} を戻しました")).ToBeVisibleAsync();
        var back = await buyer.GotoAsync(shop + "/");
        await Assert.That(back!.Status).IsEqualTo(200);
    }

    [Test]
    [DisplayName("saas: 特商法の表記を埋めていない店は売らず、埋めた店はボタンの直前に支払・引渡し・返品と表記へのリンクを出す")]
    public async Task TokushohoGate()
    {
        await Page.GotoAsync(AppHost.SaasShop("draft") + "/items/only-draft");
        await Expect(Page.GetByText("この店は準備中です。")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "購入する" })).ToHaveCountAsync(0);

        await Page.GotoAsync(AppHost.SaasShop("a") + "/items/only-a");
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "購入する" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("店 Aのreturns")).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Link, new() { Name = "特定商取引法に基づく表記" }).First.ClickAsync();
        await Expect(Page.GetByText("店 Aのseller")).ToBeVisibleAsync();
    }

    [Test]
    [DisplayName("saas: 店の連結アカウントで買い、api. の thin のイベントで支払い済みになる。別の店からは Session を引けない。全額の返金で手数料も返る")]
    public async Task ConnectCheckout()
    {
        var shop = AppHost.SaasShop("a");
        await Page.GotoAsync($"{shop}/items/only-a");
        var session = await Helpers.StartCheckout(Page);
        // 店 a の連結アカウントで、手数料 (500 円の 10%) つき
        await Assert.That(session["account"]!.GetValue<string>()).IsEqualTo("acct_e2e_a");
        await Assert.That(session["application_fee_amount"]!.GetValue<long>()).IsEqualTo(50L);
        var id = Helpers.Id(session);
        var pi = "pi_e2e_" + Guid.NewGuid().ToString("N")[..8];
        Side.PatchSession(id, new System.Text.Json.Nodes.JsonObject
        {
            ["payment_status"] = "paid",
            ["status"] = "complete",
            ["payment_intent"] = pi,
            ["customer_details"] = Helpers.Customer(Helpers.Buyer),
        });

        // まだイベントが来ていない: 確認中
        await Page.GotoAsync($"{shop}/thanks?session_id={id}");
        await Expect(Page.GetByText("お支払いの確認が取れ次第")).ToBeVisibleAsync();

        // 別の店のアカウントのイベントでは進まない (Session をそのアカウントで読めず、Stripe が再送する)
        await Assert.That((await Helpers.ThinWebhook("v1.checkout.session.completed", "acct_e2e_b", id)).Status).IsEqualTo(HttpStatusCode.InternalServerError);
        var (status, body) = await Helpers.ThinWebhook("v1.checkout.session.completed", "acct_e2e_a", id);
        await Assert.That((status, body)).IsEqualTo((HttpStatusCode.OK, "delivered"));

        await Page.GotoAsync($"{shop}/thanks?session_id={id}");
        await Page.GetByRole(AriaRole.Link, new() { Name = "注文ページを開く" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"^{Regex.Escape(shop)}/orders/"));
        // 別の店の /thanks では、その Session の注文は無い
        await Assert.That((await Page.GotoAsync($"{AppHost.SaasShop("b")}/thanks?session_id={id}"))!.Status).IsEqualTo(404);

        // 店が全額を返すと、注文が止まり、プラットフォームの手数料も返る (docs/saas.md の「PR 15」)
        var charge = "ch_e2e_" + Guid.NewGuid().ToString("N")[..8];
        var fee = "fee_e2e_" + Guid.NewGuid().ToString("N")[..8];
        Side.PutObject($"/v1/charges/{charge}", new System.Text.Json.Nodes.JsonObject { ["id"] = charge, ["object"] = "charge", ["payment_intent"] = pi, ["amount"] = 500, ["amount_refunded"] = 500, ["refunded"] = true, ["application_fee"] = fee });
        Side.PutObject($"/v1/application_fees/{fee}", new System.Text.Json.Nodes.JsonObject { ["id"] = fee, ["object"] = "application_fee", ["account"] = "acct_e2e_a", ["amount"] = 50, ["amount_refunded"] = 0, ["refunded"] = false });
        await Assert.That(await Helpers.ThinWebhook("v1.charge.refunded", "acct_e2e_a", charge)).IsEqualTo((HttpStatusCode.OK, "refunded"));
        await Assert.That(Side.GetObject($"/v1/application_fees/{fee}")["refunded"]!.GetValue<bool>()).IsTrue();
    }

    [Test]
    [DisplayName("saas: 店の決済の画面に、手数料の請求書と返還の請求書の PDF のリンクが出る")]
    public async Task FeeInvoices()
    {
        var shop = AppHost.SaasShop("a");
        Side.PutInvoice("acct_e2e_a", new JsonObject
        {
            ["id"] = "in_e2e_1",
            ["object"] = "invoice",
            ["status"] = "paid",
            ["total"] = 1234,
            ["created"] = 1_764_633_600,
            ["metadata"] = new JsonObject { ["noren_fee_month"] = "2026-11" },
            ["invoice_pdf"] = "https://pay.stripe.test/in_e2e_1.pdf",
        });
        Side.PutInvoice("acct_e2e_a", new JsonObject { ["id"] = "in_e2e_draft", ["object"] = "invoice", ["status"] = "draft", ["total"] = 9999, ["created"] = 1_764_633_601 });
        Side.PutCreditNote("acct_e2e_a", new JsonObject
        {
            ["id"] = "cn_e2e_1",
            ["object"] = "credit_note",
            ["status"] = "issued",
            ["total"] = 234,
            ["created"] = 1_764_633_602,
            ["metadata"] = new JsonObject { ["noren_refund_month"] = "2026-12" },
            ["pdf"] = "https://pay.stripe.test/cn_e2e_1.pdf",
        });

        Side.NextRole = "admin";
        await Page.GotoAsync(shop + "/admin");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(shop + "/admin");
        await Page.GotoAsync(shop + "/admin/payments");
        var section = Page.Locator("section", new() { Has = Page.GetByRole(AriaRole.Heading, new() { Name = "手数料の請求書" }) });
        await Expect(section.GetByText("請求書 2026-11")).ToBeVisibleAsync();
        await Expect(section.GetByText("返還 2026-12")).ToBeVisibleAsync();
        await Expect(section.GetByRole(AriaRole.Link, new() { Name = "PDF" })).ToHaveCountAsync(2);
        await Expect(section.GetByRole(AriaRole.Link, new() { Name = "PDF" }).First).ToHaveAttributeAsync("href", "https://pay.stripe.test/cn_e2e_1.pdf");
        // 下書きは出さない
        await Expect(section.GetByText("9,999")).ToHaveCountAsync(0);
    }

    [Test]
    [DisplayName("saas: オーナーが決済の画面で Stripe のアカウントを作り、登録が済むまでは購入できず、済むと購入が決済画面へ進む")]
    public async Task ConnectOnboarding()
    {
        var shop = AppHost.SaasShop("pay");
        // アカウントの無い店は購入のボタンが押せない
        await Page.GotoAsync($"{shop}/items/only-pay");
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "購入する" })).ToBeDisabledAsync();

        Side.NextRole = "admin";
        await Page.GotoAsync(shop + "/admin");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(shop + "/admin");
        await Page.GetByRole(AriaRole.Link, new() { Name = "決済", Exact = true }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(shop + "/admin/payments");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Stripe のアカウントを作る" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "偽の登録の画面" })).ToBeVisibleAsync();

        // 登録を済ませずに戻る: まだ。購入は Stripe が断り、その言葉が出る
        await Page.GotoAsync(shop + "/admin/payments");
        await Expect(Page.GetByText("まだ決済を受け付けていません")).ToBeVisibleAsync();
        await Page.GotoAsync($"{shop}/items/only-pay");
        await Page.GetByRole(AriaRole.Button, new() { Name = "購入する" }).ClickAsync();
        await Expect(Page.GetByText("この店は今、決済を受け付けていません")).ToBeVisibleAsync();

        // 登録を続けて済ませると、戻り先の画面が Stripe から読んで「受け付けています」
        await Page.GotoAsync(shop + "/admin/payments");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Stripe で登録を続ける" }).ClickAsync();
        await Page.GetByRole(AriaRole.Link, new() { Name = "登録を済ませる" }).ClickAsync();
        await Page.GetByRole(AriaRole.Link, new() { Name = "店に戻る" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(shop + "/admin/payments");
        await Expect(Page.GetByText("決済を受け付けています")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Stripe で登録を続ける" })).ToHaveCountAsync(0);

        await Page.GotoAsync($"{shop}/items/only-pay");
        var session = await Helpers.StartCheckout(Page);
        await Assert.That(session["account"]!.GetValue<string>()).StartsWith("acct_e2e_new_");
    }

    [Test]
    [DisplayName("saas: owner が独自ドメインを足して TXT で確かめて正式にすると、そのドメインで店とログインが動き、サブドメインから 301")]
    public async Task CustomDomain()
    {
        var shop = AppHost.SaasShop("dom");
        Side.NextRole = "admin";
        await Page.GotoAsync(shop + "/admin");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(shop + "/admin");
        await Page.GetByRole(AriaRole.Link, new() { Name = "ドメイン", Exact = true }).ClickAsync();
        await Page.GetByLabel("足すドメイン").FillAsync(AppHost.CustomDomain);
        await Page.GetByRole(AriaRole.Button, new() { Name = "足す", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Cloudflare: 有効")).ToBeVisibleAsync();

        // TXT が無いうちは正式にできない
        await Page.GetByRole(AriaRole.Button, new() { Name = "正式にする" }).ClickAsync();
        await Expect(Page.GetByText($"_noren.{AppHost.CustomDomain} の TXT が見つかりません")).ToBeVisibleAsync();

        // 画面に出た値を TXT に置く
        var txt = await Page.Locator("dd code").Nth(3).TextContentAsync();
        Side.Txt[$"_noren.{AppHost.CustomDomain}"] = txt!;
        await Page.GetByRole(AriaRole.Button, new() { Name = "正式にする" }).ClickAsync();

        // 新しい origin へ移り、そこで改めてログインする (クッキーは Host ごと)
        await Page.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(AppHost.CustomOrigin + "/admin/domain");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = $"{AppHost.CustomDomain} (正式)" })).ToBeVisibleAsync();

        // サブドメインは独自ドメインへ 301 (パスを保つ)
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var req = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:4176/about?x=1");
        req.Headers.Host = $"dom.{AppHost.SaasBase}";
        using var res = await http.SendAsync(req);
        await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.MovedPermanently);
        await Assert.That(res.Headers.Location?.ToString()).IsEqualTo(AppHost.CustomOrigin + "/about?x=1");

        // 外すとサブドメインに戻る
        await Page.GetByRole(AriaRole.Button, new() { Name = "外す" }).ClickAsync();
        await Page.GotoAsync(shop + "/");
        await Expect(Page).ToHaveURLAsync(shop + "/");
    }
}

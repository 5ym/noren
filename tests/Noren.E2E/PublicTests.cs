using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Noren.E2E;

/// <summary>公開ページ</summary>
[NotInParallel(Serial)]
[RetryOnCi]
public class PublicTests : E2ETest
{
    [Test]
    [DisplayName("トップ: 店名と、最初の起動で入った見本の商品と、購入の流れが出る")]
    public async Task Top()
    {
        await Page.GotoAsync("/");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "商品一覧" })).ToBeVisibleAsync();
        await Expect(Page.GetByText(new Regex(@"^\d+ 点$"))).ToBeVisibleAsync();
        foreach (var name in new[] { "見本のダウンロード商品", "見本の T シャツ", "見本の入場チケット" })
            await Expect(Page.GetByRole(AriaRole.Link, new() { NameRegex = new Regex(Regex.Escape(name)) })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "ご購入の流れ" })).ToBeVisibleAsync();
    }

    [Test]
    [DisplayName("商品ページ: 物販は種類ごとの数量と当日払いの予約、ダウンロードは購入だけ")]
    public async Task ItemPages()
    {
        await Page.GotoAsync("/items/sample-tshirt");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "見本の T シャツ" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("¥2,500")).ToBeVisibleAsync();
        foreach (var size in new[] { "S", "M", "L", "XL" })
            await Expect(Page.GetByLabel(size, new() { Exact = true })).ToHaveValueAsync("0");
        await Expect(Page.GetByText("当日払いで予約する(会場で現金)")).ToBeVisibleAsync();

        await Page.GotoAsync("/items/sample-guide");
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "購入する" })).ToBeEnabledAsync();
        await Expect(Page.GetByText("sample.txt")).ToBeVisibleAsync();
        await Expect(Page.GetByText("当日払いで予約")).ToHaveCountAsync(0);
        // 他の商品が並ぶ (自分は除く)
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "他の商品" })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { NameRegex = new Regex("見本のダウンロード商品") })).ToHaveCountAsync(0);
    }

    [Test]
    [DisplayName("数量を 1 つも選ばずに買おうとすると、その場で断る")]
    public async Task NoQuantity()
    {
        await Page.GotoAsync("/items/sample-tshirt");
        await Page.GetByRole(AriaRole.Button, new() { Name = "購入する" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Alert)).ToContainTextAsync("数量を選んでください");
    }

    [Test]
    [DisplayName("特定商取引法の表と、お店について")]
    public async Task Tokushoho()
    {
        await Page.GotoAsync("/tokushoho");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "特定商取引法に基づく表記" })).ToBeVisibleAsync();
        await Expect(Page.Locator("tr", new() { HasText = "販売業者" })).ToBeVisibleAsync();

        // 本文は管理画面の設定で変わる (AdminTests が書き換える) ので、見出しと事業者情報へのリンクだけ
        await Page.GotoAsync("/about");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, NameRegex = new Regex("について$") })).ToBeVisibleAsync();
        await Expect(Page.Locator("main").GetByRole(AriaRole.Link, new() { Name = "特定商取引法に基づく表記" })).ToBeVisibleAsync();
    }

    [Test]
    [DisplayName("フォーム: 名前の無い POST・画面に無いフォームの名前・トークンの無い POST・フォームでない本文は 400、通れば絶対 URL の 302")]
    public async Task FormRules()
    {
        await Page.GotoAsync("/items/sample-ticket");
        var token = await Page.Locator("input[name=__RequestVerificationToken]").First.GetAttributeAsync("value") ?? "";
        var qty = await Page.Locator("input[type=number]").First.GetAttributeAsync("name") ?? "";
        // ブラウザのクッキー (改ざん防止) をそのまま使う
        async Task<IAPIResponse> Post(params (string Key, string Value)[] fields)
        {
            var form = Page.APIRequest.CreateFormData();
            foreach (var (k, v) in fields) form.Append(k, v);
            return await Page.APIRequest.PostAsync("/items/sample-ticket", new() { Form = form, MaxRedirects = 0 });
        }
        var order = new[] { (qty, "1"), ("act", "reserve"), ("email", "form-rules@example.test"), ("name", "フォーム 太郎") };

        await Assert.That((await Post([("__RequestVerificationToken", token), .. order])).Status).IsEqualTo(400).Because("_handler が無い");
        await Assert.That((await Post([("_handler", "code"), ("__RequestVerificationToken", token), .. order])).Status).IsEqualTo(400).Because("この画面に無いフォーム");
        await Assert.That((await Post([("_handler", "buy"), .. order])).Status).IsEqualTo(400).Because("トークンが無い");
        await Assert.That((await Post([("_handler", "buy"), ("_handler", "buy"), ("__RequestVerificationToken", token), .. order])).Status).IsEqualTo(400).Because("_handler が 2 つ");
        var json = await Page.APIRequest.PostAsync("/items/sample-ticket", new() { DataString = "{}", Headers = new Dictionary<string, string> { ["content-type"] = "application/json" }, MaxRedirects = 0 });
        await Assert.That(json.Status).IsEqualTo(400).Because("フォームでない本文");

        var ok = await Post([("_handler", "buy"), ("__RequestVerificationToken", token), .. order]);
        await Assert.That(ok.Status).IsEqualTo(302);
        await Assert.That(ok.Headers["location"]).Matches(new Regex(@"^http://127\.0\.0\.1:\d+/orders/[A-Za-z0-9_-]{43}\?new=1$"));
    }

    [Test]
    [DisplayName("非公開・存在しない商品と注文は 404、管理とスタッフの画面は未ログインだとログインへ")]
    public async Task NotFoundAndLoginGate()
    {
        await Assert.That((await Request.GetAsync("/items/nope")).Status).IsEqualTo(404);
        await Assert.That((await Request.GetAsync("/orders/nope")).Status).IsEqualTo(404);
        await Assert.That((await Request.GetAsync("/dl/nope/x/y")).Status).IsEqualTo(404);
        // fetch (HTML を要求しない) は 401。画面の読み込みだけログインへ送る
        // 大文字で書いても同じ (ルーティングは大文字小文字を区別しない)
        foreach (var path in new[] { "/admin", "/staff", "/staff/o/ABCDEFGHJKLM", "/ADMIN", "/Staff/List" })
        {
            var res = await Request.GetAsync(path, new() { Headers = new Dictionary<string, string> { ["accept"] = "application/json" } });
            await Assert.That(res.Status).IsEqualTo(401).Because(path);
        }
        // ファイルの書き込みも、ログインが無ければ 401 (大文字で書いても)
        foreach (var path in new[] { "/admin/sample-guide/files/x.txt", "/ADMIN/sample-guide/files/x.txt" })
            await Assert.That((await Request.PutAsync(path, new() { DataString = "x" })).Status).IsEqualTo(401).Because(path);
        var scan = await Request.GetAsync("/staff/scan", new() { Headers = new Dictionary<string, string> { ["accept"] = "text/html" }, MaxRedirects = 0 });
        await Assert.That(scan.Status).IsEqualTo(302);
        await Assert.That(scan.Headers["location"]).IsEqualTo("/login?to=%2Fstaff%2Fscan");
    }
}

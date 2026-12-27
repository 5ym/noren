using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Noren.E2E;

/// <summary>公開ページ</summary>
[TestClass]
[RetryOnCi]
public class PublicTests : E2ETest
{
    [TestMethod(DisplayName = "トップ: 店名と、最初の起動で入った見本の商品と、購入の流れが出る")]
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

    [TestMethod(DisplayName = "圧縮して返す。よそのサイトから始まった要求には圧縮しない")]
    [DataRow("same-origin", "gzip")]
    [DataRow("cross-site", "")]
    [DataRow("same-site", "")]
    public async Task Compressed(string site, string encoding)
    {
        using var http = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, AppHost.Url);
        req.Headers.AcceptEncoding.ParseAdd("gzip");
        req.Headers.Add("Sec-Fetch-Site", site);
        using var res = await http.SendAsync(req, TestContext.CancellationToken);
        Assert.AreEqual(encoding, res.Content.Headers.ContentEncoding.ToString());
    }

    [TestMethod(DisplayName = "商品ページ: 物販は種類ごとの数量と当日払いの予約、ダウンロードは購入だけ")]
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

    [TestMethod(DisplayName = "数量を 1 つも選ばずに買おうとすると、その場で断る")]
    public async Task NoQuantity()
    {
        await Page.GotoAsync("/items/sample-tshirt");
        await Page.GetByRole(AriaRole.Button, new() { Name = "購入する" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Alert)).ToContainTextAsync("数量を選んでください");
    }

    [TestMethod(DisplayName = "特定商取引法の表と、お店について")]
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

    [TestMethod(DisplayName = "フォーム: 名前の無い POST・画面に無いフォームの名前・トークンの無い POST・フォームでない本文は 400、通れば絶対 URL の 302")]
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

        Assert.AreEqual(400, (await Post([("__RequestVerificationToken", token), .. order])).Status, "_handler が無い");
        Assert.AreEqual(400, (await Post([("_handler", "code"), ("__RequestVerificationToken", token), .. order])).Status, "この画面に無いフォーム");
        Assert.AreEqual(400, (await Post([("_handler", "buy"), .. order])).Status, "トークンが無い");
        Assert.AreEqual(400, (await Post([("_handler", "buy"), ("_handler", "buy"), ("__RequestVerificationToken", token), .. order])).Status, "_handler が 2 つ");
        var json = await Page.APIRequest.PostAsync("/items/sample-ticket", new() { DataString = "{}", Headers = new Dictionary<string, string> { ["content-type"] = "application/json" }, MaxRedirects = 0 });
        Assert.AreEqual(400, json.Status, "フォームでない本文");

        var ok = await Post([("_handler", "buy"), ("__RequestVerificationToken", token), .. order]);
        Assert.AreEqual(302, ok.Status);
        Assert.MatchesRegex(new Regex(@"^http://127\.0\.0\.1:\d+/orders/[A-Za-z0-9_-]{43}\?new=1$"), ok.Headers["location"]);
    }

    [TestMethod(DisplayName = "非公開・存在しない商品と注文は 404、管理とスタッフの画面は未ログインだとログインへ")]
    public async Task NotFoundAndLoginGate()
    {
        Assert.AreEqual(404, (await Request.GetAsync("/items/nope")).Status);
        Assert.AreEqual(404, (await Request.GetAsync("/orders/nope")).Status);
        Assert.AreEqual(404, (await Request.GetAsync("/dl/nope/x/y")).Status);
        // fetch (HTML を要求しない) は 401。画面の読み込みだけログインへ送る
        // 大文字で書いても同じ (ルーティングは大文字小文字を区別しない)
        foreach (var path in new[] { "/admin", "/staff", "/staff/o/ABCDEFGHJKLM", "/ADMIN", "/Staff/List" })
        {
            var res = await Request.GetAsync(path, new() { Headers = new Dictionary<string, string> { ["accept"] = "application/json" } });
            Assert.AreEqual(401, res.Status, path);
        }
        // ファイルの書き込みも、ログインが無ければ 401 (大文字で書いても)
        foreach (var path in new[] { "/admin/sample-guide/files/x.txt", "/ADMIN/sample-guide/files/x.txt" })
            Assert.AreEqual(401, (await Request.PutAsync(path, new() { DataString = "x" })).Status, path);
        var scan = await Request.GetAsync("/staff/scan", new() { Headers = new Dictionary<string, string> { ["accept"] = "text/html" }, MaxRedirects = 0 });
        Assert.AreEqual(302, scan.Status);
        Assert.AreEqual("/login?to=%2Fstaff%2Fscan", scan.Headers["location"]);
    }
}

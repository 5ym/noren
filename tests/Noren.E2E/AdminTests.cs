using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Noren.E2E;

/// <summary>管理画面</summary>
[NotInParallel(Serial)]
[RetryOnCi]
public class AdminTests : E2ETest
{
    [Test]
    [DisplayName("ダウンロード商品を作り、公開ページの形のまま編集し、公開側に反映される")]
    public async Task EditDownloadProduct()
    {
        await Helpers.CreateProduct(Page, "e2e-book", "E2E 商品", 1200);

        // 名前・価格・通常価格。通常価格を入れると割引率の予告が出る
        await Page.GetByPlaceholder("商品名").FillAsync("E2E の手引き");
        await Page.Locator("input[name=\"price\"]").FillAsync("1200");
        await Page.Locator("input[name=\"listPrice\"]").FillAsync("1500");
        await Expect(Page.GetByText("20%OFF と出ます")).ToBeVisibleAsync();
        // 予告は公開側の Catalog.OffPercent と同じ丸め (偶数への丸め: 62.5 → 62)。丸めて 0% なら出さない
        var off = Page.Locator("[data-off]");
        await Page.Locator("input[name=\"price\"]").FillAsync("75");
        await Page.Locator("input[name=\"listPrice\"]").FillAsync("200");
        await Expect(off).ToHaveTextAsync("62%OFF と出ます");
        await Page.Locator("input[name=\"price\"]").FillAsync("999");
        await Page.Locator("input[name=\"listPrice\"]").FillAsync("1000");
        await Expect(off).ToBeHiddenAsync();
        await Page.Locator("input[name=\"price\"]").FillAsync("1200");
        await Page.Locator("input[name=\"listPrice\"]").FillAsync("1500");
        await Expect(Page.GetByText("20%OFF と出ます")).ToBeVisibleAsync();

        // 説明は contenteditable のエディタ。文字は先に全部打ち、行を選んでからツールバーで見出し・太字にする。
        // (ツールバーを押した直後にキーを送ると、焦点がボタンか編集域か走った回で変わる)
        var editor = Page.Locator("[contenteditable=\"true\"]");
        await editor.ClickAsync();
        await editor.PressSequentiallyAsync("収録内容");
        await editor.PressAsync("Enter");
        await editor.PressSequentiallyAsync("使い方の手引きです。");
        await editor.Locator("p").First.ClickAsync();
        await editor.PressAsync("Home");
        await editor.PressAsync("Shift+End");
        await Page.GetByRole(AriaRole.Button, new() { Name = "見出し", Exact = true }).ClickAsync();
        await Expect(editor.Locator("h2")).ToHaveTextAsync("収録内容");
        await editor.Locator("p").Last.ClickAsync();
        await editor.PressAsync("Home");
        await editor.PressAsync("Shift+End");
        await Page.GetByTitle("太字").ClickAsync();
        await Expect(editor.Locator("strong")).ToHaveTextAsync("使い方の手引きです。");

        // Windows 専用に。ダウンロード商品には当日払いの札は出ない
        await Page.GetByText("Windows パソコン専用").ClickAsync();
        await Expect(Page.GetByText("当日払いの予約を受ける")).ToHaveCountAsync(0);

        await Page.GetByRole(AriaRole.Button, new() { Name = "保存", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("保存しました")).ToBeVisibleAsync();

        // 公開側: 太字と見出しが HTML として出て、script は出ない
        await Page.GotoAsync("/items/e2e-book");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "E2E の手引き" })).ToBeVisibleAsync();
        await Expect(Page.Locator("div.prose strong", new() { HasText = "使い方の手引きです。" })).ToBeVisibleAsync();
        await Expect(Page.Locator("div.prose h2", new() { HasText = "収録内容" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Windows パソコン専用")).ToBeVisibleAsync();
        await Expect(Page.GetByText("20%OFF")).ToBeVisibleAsync();
        // ファイルが無いのでまだ買えない
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "準備中" })).ToBeDisabledAsync();
    }

    [Test]
    [DisplayName("送るファイル: MIME を持たない .iso も入り、入ると買える")]
    public async Task UploadIso()
    {
        await Helpers.CreateProduct(Page, "e2e-iso", "ISO 商品");
        await Helpers.UploadFile(Page, "manual.iso", new string('x', 2048));
        await Expect(Page.GetByText("販売中")).ToBeVisibleAsync();
        await Page.GotoAsync("/items/e2e-iso");
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "購入する" })).ToBeEnabledAsync();
        await Expect(Page.GetByText("manual.iso")).ToBeVisibleAsync();

        // 外すと準備中に戻る
        await Page.GotoAsync("/admin/e2e-iso");
        await Page.Locator("li", new() { HasText = "manual.iso" }).GetByRole(AriaRole.Button, new() { Name = "削除" }).ClickAsync();
        await Expect(Page.GetByText("準備中 (ファイル無し)")).ToBeVisibleAsync();
    }

    [Test]
    [DisplayName("物販: 種類(サイズ)を足して並べ替え、当日払いの予約を受ける。公開側に数量の欄が出る")]
    public async Task GoodsVariants()
    {
        await Helpers.CreateProduct(Page, "e2e-shirt", "E2E シャツ", 3000, "goods");
        await Expect(Page.GetByText("送るファイル")).ToHaveCountAsync(0);
        await Helpers.AddVariants(Page, "S", "M", "L");
        await Assert.That(string.Join(",", await Helpers.VariantNames(Page))).IsEqualTo("S,M,L");
        await Page.GetByRole(AriaRole.Button, new() { Name = "L を前へ" }).ClickAsync();
        await Helpers.Eventually(async () => (await Helpers.VariantNames(Page)).SequenceEqual(["S", "L", "M"]), "S, L, M の順");
        await Page.GetByRole(AriaRole.Button, new() { Name = "S を削除" }).ClickAsync();
        await Helpers.Eventually(async () => (await Helpers.VariantNames(Page)).SequenceEqual(["L", "M"]), "L, M の順");

        await Page.GetByText("当日払いの予約を受ける").ClickAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "保存", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("保存しました")).ToBeVisibleAsync();
        // 物販はファイルが無くても、公開なら販売中
        await Expect(Page.GetByText("販売中")).ToBeVisibleAsync();

        await Page.GotoAsync("/items/e2e-shirt");
        await Expect(Page.GetByText("会場で受け取り").First).ToBeVisibleAsync();
        await Expect(Page.GetByLabel("L", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByLabel("M", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByLabel("S", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(Page.GetByText("当日払いで予約する(会場で現金)")).ToBeVisibleAsync();
    }

    [Test]
    [DisplayName("チケット: 種類の無いチケットは数量だけを選ぶ")]
    public async Task TicketWithoutVariants()
    {
        await Helpers.CreateProduct(Page, "e2e-ticket", "E2E 入場券", 1500, "ticket");
        await Page.GotoAsync("/items/e2e-ticket");
        await Expect(Page.GetByText("入場チケット").First).ToBeVisibleAsync();
        await Expect(Page.GetByLabel("E2E 入場券", new() { Exact = true })).ToHaveValueAsync("1");
        await Expect(Page.GetByText("受付で、メールの注文ページの QR")).ToBeVisibleAsync();
    }

    [Test]
    [DisplayName("画像: 複数入れて、代表を入れ替え、外す。公開側はメイン + サムネイル")]
    public async Task Images()
    {
        await Helpers.CreateProduct(Page, "e2e-img", "画像商品");
        var add = Page.Locator("input[type=\"file\"][name=\"image\"]");
        await add.SetInputFilesAsync(
        [
            new FilePayload { Name = "a.png", MimeType = "image/png", Buffer = Helpers.Png },
            new FilePayload { Name = "b.png", MimeType = "image/png", Buffer = Helpers.Png },
        ]);
        var thumbs = Page.Locator("ul.pics li");
        await Expect(thumbs).ToHaveCountAsync(2);
        await Expect(thumbs.Nth(0).GetByText("代表")).ToBeVisibleAsync();

        // 2 枚目を前へ → 代表が入れ替わる (画像の URL の名前で見る)
        var srcBefore = await thumbs.Nth(1).Locator("img").GetAttributeAsync("src");
        await thumbs.Nth(1).HoverAsync();
        await thumbs.Nth(1).GetByTitle("前へ").ClickAsync();
        await Expect(thumbs.Nth(0).GetByText("代表")).ToBeVisibleAsync();
        var srcAfter = await thumbs.Nth(0).Locator("img").GetAttributeAsync("src");
        await Assert.That(srcAfter?.Split('?')[0]).IsEqualTo("/products/e2e-img/images/01.png");
        await Assert.That(srcBefore?.Split('?')[0]).IsEqualTo("/products/e2e-img/images/02.png");

        // 公開側: メイン画像とサムネイル 2 つ。拡大して Esc で閉じる
        await Page.GotoAsync("/items/e2e-img");
        await Expect(Page.Locator("figure img").First).ToHaveAttributeAsync("src", new Regex(@"images/01\.png"));
        await Expect(Page.GetByRole(AriaRole.Link, new() { NameRegex = new Regex("枚目を見る") })).ToHaveCountAsync(2);
        await Page.Locator("figure [data-zoom]").ClickAsync();
        var dialog = Page.GetByRole(AriaRole.Dialog);
        await Expect(dialog).ToBeVisibleAsync();
        await Page.Keyboard.PressAsync("Escape");
        await Expect(dialog).ToBeHiddenAsync();

        // 1 枚外す
        await Page.GotoAsync("/admin/e2e-img");
        await thumbs.Nth(0).HoverAsync();
        await thumbs.Nth(0).GetByTitle("外す").ClickAsync();
        await Expect(thumbs).ToHaveCountAsync(1);
    }

    [Test]
    [DisplayName("非公開にすると一覧からも URL からも消え、削除は slug を打たないと効かない")]
    public async Task HideAndDelete()
    {
        await Helpers.CreateProduct(Page, "e2e-hide", "隠す商品");
        await Page.GetByText("公開中").ClickAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "保存", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("保存しました")).ToBeVisibleAsync();
        await Assert.That((await Page.APIRequest.GetAsync("/items/e2e-hide")).Status).IsEqualTo(404);
        await Page.GotoAsync("/");
        await Expect(Page.GetByRole(AriaRole.Link, new() { NameRegex = new Regex("隠す商品") })).ToHaveCountAsync(0);

        await Page.GotoAsync("/admin/e2e-hide");
        var danger = Page.Locator("details.fold", new() { HasText = "この商品を削除" });
        await danger.Locator("summary").ClickAsync();
        await Expect(danger).ToHaveAttributeAsync("open", "");
        await Page.GetByPlaceholder("e2e-hide").FillAsync("wrong");
        await Page.GetByRole(AriaRole.Button, new() { Name = "この商品を削除" }).ClickAsync();
        await Expect(Page.GetByText("slug をそのまま入力")).ToBeVisibleAsync();
        // 打ち間違えたときは、削除の欄を開いたまま返す。そのまま正しい slug
        await Expect(danger).ToHaveAttributeAsync("open", "");
        await Page.GetByPlaceholder("e2e-hide").FillAsync("e2e-hide");
        await Page.GetByRole(AriaRole.Button, new() { Name = "この商品を削除" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/admin$"));
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "隠す商品" })).ToHaveCountAsync(0);
    }

    [Test]
    [DisplayName("お店の設定: 店の名前・問い合わせ先・お店について・特定商取引法の表記が公開側に出る")]
    public async Task ShopSettings()
    {
        await Helpers.Login(Page);
        // single に決済の画面 (saas の連結アカウント) は無く、タブも無い (docs/saas.md の「PR 14」)
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "決済", Exact = true })).ToHaveCountAsync(0);
        await Assert.That((await Page.GotoAsync("/admin/payments"))!.Status).IsEqualTo(404);
        await Page.GotoAsync("/admin");
        await Page.GetByRole(AriaRole.Link, new() { Name = "お店の設定" }).ClickAsync();
        await Page.GetByLabel(new Regex("^店の名前")).FillAsync("E2E の店");
        await Page.GetByLabel(new Regex("^問い合わせ先")).FillAsync("info@example.test");
        await Page.GetByLabel(new Regex("^運営者")).FillAsync("見本 運営");
        await Page.GetByLabel(new Regex("^リンク")).FillAsync("サイト https://example.com");
        await Page.GetByLabel("販売業者").FillAsync("E2E の店");
        await Page.GetByLabel(new Regex("^電話番号")).FillAsync("");
        var editor = Page.Locator("[contenteditable=\"true\"]");
        await editor.ClickAsync();
        await editor.PressAsync("ControlOrMeta+a");
        await editor.PressSequentiallyAsync("E2E のお店の紹介です。");
        await Page.GetByRole(AriaRole.Button, new() { Name = "保存", Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Status)).ToHaveTextAsync("保存しました");

        await Page.GotoAsync("/about");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "E2E の店について" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("E2E のお店の紹介です。")).ToBeVisibleAsync();
        await Expect(Page.Locator("footer")).ToContainTextAsync("info@example.test");
        await Expect(Page.Locator("footer")).ToContainTextAsync("運営 見本 運営");
        await Expect(Page.Locator("footer").GetByRole(AriaRole.Link, new() { Name = "サイト" })).ToHaveAttributeAsync("href", "https://example.com");
        await Page.GotoAsync("/tokushoho");
        await Expect(Page.Locator("tr", new() { HasText = "販売業者" })).ToContainTextAsync("E2E の店");
        // 空にした行は出さない。連絡先は問い合わせ先
        await Expect(Page.Locator("tr", new() { HasText = "電話番号" })).ToHaveCountAsync(0);
        await Expect(Page.GetByRole(AriaRole.Row, new() { NameRegex = new Regex("^連絡先") })).ToContainTextAsync("info@example.test");
        await Expect(Page).ToHaveTitleAsync(new Regex("E2E の店"));

        // 正しくないリンクは保存しない
        await Page.GotoAsync("/admin/settings");
        await Page.GetByLabel(new Regex("^リンク")).FillAsync("悪い javascript:alert(1)");
        await Page.GetByRole(AriaRole.Button, new() { Name = "保存", Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Alert)).ToContainTextAsync("リンクは");
    }

    [Test]
    [DisplayName("ロール: スタッフは管理画面を開けず、ロールの無い人はログインできない")]
    public async Task Roles()
    {
        await Helpers.Login(Page, "staff");
        await Assert.That((await Page.APIRequest.GetAsync("/admin")).Status).IsEqualTo(403);
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "管理", Exact = true })).ToHaveCountAsync(0);
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "スタッフ", Exact = true })).ToBeVisibleAsync();

        await Helpers.Logout(Page);
        Side.NextRole = "none";
        try
        {
            var res = await Page.GotoAsync("/login?to=/staff");
            await Assert.That(res?.Status).IsEqualTo(403);
            await Expect(Page.GetByText(new Regex("ロール admin も staff も持っていません"))).ToBeVisibleAsync();
        }
        finally
        {
            Side.NextRole = "admin";
        }
    }
}

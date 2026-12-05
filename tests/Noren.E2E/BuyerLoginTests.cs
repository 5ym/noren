using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Noren.E2E;

/// <summary>買う人のメールのログイン (/me。docs/saas.md の「PR 6」)。AppHost は BUYER_LOGIN=email で上げる</summary>
[NotInParallel(Serial)]
[RetryOnCi]
public partial class BuyerLoginTests : E2ETest
{
    const string Me = "me-buyer@example.test";
    /// <summary>OIDC の人につなぐアドレス (ほかのテストのアドレスと分ける。テストの順で一覧が変わらないように)</summary>
    const string Linked = "me-linked@example.test";

    [Before(Class)]
    public static async Task Orders()
    {
        await using var context = await NewContext();
        var page = await context.NewPageAsync();
        await Helpers.CreateProduct(page, "e2e-me", "マイページの品", 700);
        await Helpers.UploadFile(page, "data.zip", "zip bytes");
        // 自分の注文 (アドレスは大文字まじり) と、他人の注文
        foreach (var email in new[] { "Me-Buyer@Example.test", "someone-else@example.test", Linked })
        {
            await page.GotoAsync("/items/e2e-me");
            var session = await Helpers.StartCheckout(page);
            var paid = Side.PatchSession(Helpers.Id(session), new JsonObject
            {
                ["payment_status"] = "paid",
                ["status"] = "complete",
                ["customer_details"] = new JsonObject { ["email"] = email, ["name"] = "マイ 太郎" },
            });
            var res = await Helpers.Webhook(context.APIRequest, paid);
            await Assert.That(await res.TextAsync()).IsEqualTo("delivered");
        }
    }

    [Before(Test)]
    public void ClearBoxes() => Side.ClearMails();

    async Task<Mail> AskMail()
    {
        await Page.GotoAsync("/me");
        await Page.GetByLabel("ご注文のときのメールアドレス").FillAsync("ME-BUYER@example.test");
        await Page.GetByRole(AriaRole.Button, new() { Name = "ログインのメールを送る" }).ClickAsync();
        await Expect(Page.GetByText(new Regex("メールを送りました"))).ToBeVisibleAsync();
        Mail? mail = null;
        await Helpers.Eventually(() => Task.FromResult((mail = Helpers.LastMailTo(Me)) is not null), "ログインのメール");
        return mail!;
    }

    async Task SeeOnlyMyOrder()
    {
        await Expect(Page).ToHaveURLAsync(new Regex("/me$"));
        await Expect(Page.GetByText($"{Me} でログインしています")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "マイページの品" })).ToHaveCountAsync(1);
        await Page.GetByRole(AriaRole.Link, new() { Name = "マイページの品" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/orders/"));
        await Page.GotoAsync("/me");
        await Page.GetByRole(AriaRole.Button, new() { Name = "ログアウト" }).ClickAsync();
        await Expect(Page.GetByLabel("ご注文のときのメールアドレス")).ToBeVisibleAsync();
    }

    [Test]
    [DisplayName("メールのコードでログインし、自分の注文だけが一覧に出る")]
    public async Task Code()
    {
        var mail = await AskMail();
        var code = CodeIn().Match(mail.Text).Groups[1].Value;
        await Page.GetByLabel("メールの 6 桁のコード").FillAsync(code);
        await Page.GetByRole(AriaRole.Button, new() { Name = "ログインする" }).ClickAsync();
        await SeeOnlyMyOrder();
    }

    [Test]
    [DisplayName("メールのリンクは頼んだブラウザでだけログインでき、開いただけでは使われない")]
    public async Task Link()
    {
        var mail = await AskMail();
        var link = new Uri(LinkIn().Match(mail.Text).Value).PathAndQuery;
        // 別のブラウザで開いても入れない (先に開いても、リンクは使われない)
        await using (var other = await NewContext())
        {
            var page = await other.NewPageAsync();
            await page.GotoAsync(link);
            await page.GetByRole(AriaRole.Button, new() { Name = "ログインする" }).ClickAsync();
            await Expect(page.GetByText(new Regex("メールを頼んだブラウザで開くか"))).ToBeVisibleAsync();
        }
        await Page.GotoAsync(link);
        await Page.GetByRole(AriaRole.Button, new() { Name = "ログインする" }).ClickAsync();
        await SeeOnlyMyOrder();
    }

    [Test]
    [DisplayName("OIDC でログインして買うと一覧に出て、コードでアドレスをつなぐとアドレスの注文も出る。管理者のロールがあっても管理者にはならない")]
    public async Task Oidc()
    {
        Side.NextRole = "admin";
        await Page.GotoAsync("/me");
        await Page.GetByRole(AriaRole.Link, new() { Name = "テスト IdP でログイン" }).ClickAsync();
        await Expect(Page.GetByText("テスト IdP でログインしています")).ToBeVisibleAsync();
        var cookies = await Page.Context.CookiesAsync();
        await Assert.That(cookies.Any(c => c.Name == "noren_session")).IsFalse();
        await Assert.That(cookies.Any(c => c.Name == "noren_buyer")).IsTrue();

        // ログインしたまま買うと、Checkout のアドレスが違っても自分の一覧に出る
        await Page.GotoAsync("/items/e2e-me");
        var session = await Helpers.StartCheckout(Page);
        var paid = Side.PatchSession(Helpers.Id(session), new JsonObject
        {
            ["payment_status"] = "paid",
            ["status"] = "complete",
            ["customer_details"] = new JsonObject { ["email"] = "oidc-checkout@example.test", ["name"] = "OIDC 太郎" },
        });
        await Assert.That(await (await Helpers.Webhook(Request, paid)).TextAsync()).IsEqualTo("delivered");
        await Page.GotoAsync("/me");
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "マイページの品" })).ToHaveCountAsync(1);

        // 10 分のうちは、アドレスをつなげる。つなぐとそのアドレスの注文も出る
        await Page.GetByLabel("ご注文のときのメールアドレス").FillAsync(Linked);
        await Page.GetByRole(AriaRole.Button, new() { Name = "確認のメールを送る" }).ClickAsync();
        Mail? mail = null;
        await Helpers.Eventually(() => Task.FromResult((mail = Helpers.LastMailTo(Linked)) is not null), "確認のメール");
        await Page.GetByLabel("メールの 6 桁のコード").FillAsync(CodeIn().Match(mail!.Text).Groups[1].Value);
        await Page.GetByRole(AriaRole.Button, new() { Name = "つなぐ" }).ClickAsync();
        await Expect(Page.GetByText($"{Linked} でログインしています")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "マイページの品" })).ToHaveCountAsync(2);
    }

    [GeneratedRegex(@"コード: (\d{6})")]
    private static partial Regex CodeIn();

    [GeneratedRegex(@"http://127\.0\.0\.1:4173/me/link\?t=[\w-]+")]
    private static partial Regex LinkIn();
}

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Noren.E2E;

/// <summary>Checkout から注文ページまで</summary>
[NotInParallel(Serial)]
[RetryOnCi]
public partial class OrdersTests : E2ETest
{
    [Before(Class)]
    public static async Task PaidProduct()
    {
        await using var context = await NewContext();
        var page = await context.NewPageAsync();
        await Helpers.CreateProduct(page, "e2e-paid", "納品テスト", 500);
        await Helpers.UploadFile(page, "data.zip", "zip bytes");
    }

    [Before(Test)]
    public void ClearBoxes()
    {
        Side.ClearMails();
        Side.ClearPosts();
    }

    [Test]
    [DisplayName("署名が無い・合わないものは 400 で、何も送らない")]
    public async Task BadSignature()
    {
        var bad = await Helpers.Webhook(Request, new JsonObject { ["id"] = "cs_test_bad" }, secret: "whsec_other");
        await Assert.That(bad.Status).IsEqualTo(400);
        var none = await Request.PostAsync("/api/stripe/webhook", new()
        {
            DataString = "{}",
            Headers = new Dictionary<string, string> { ["content-type"] = "application/json" },
        });
        await Assert.That(none.Status).IsEqualTo(400);
        await Assert.That(Side.Mails()).IsEmpty();
    }

    [Test]
    [DisplayName("ダウンロード: 購入する → 決済 → ファイル添付のメール、リンクと注文ページから落とせる、二度目は送らない")]
    public async Task Download()
    {
        await Page.GotoAsync("/items/e2e-paid");
        var session = await Helpers.StartCheckout(Page);
        await Assert.That(session["amount_total"]!.GetValue<long>()).IsEqualTo(500);
        var paid = await Helpers.PayByCard(Request, session);

        var sent = Side.Mails();
        await Assert.That(sent).Count().IsEqualTo(2);
        var mail = sent.FirstOrDefault(m => m.To.Contains(Helpers.Buyer.Email));
        var shop = sent.FirstOrDefault(m => m.To.Contains("shop@example.test"));
        await Assert.That(mail?.Subject).Contains("納品テスト をお送りします");
        await Assert.That(mail?.Raw).Contains("filename=\"data.zip\"");
        await Assert.That(shop?.Text).Contains(Helpers.Buyer.Email);

        // メールのリンクは実ファイルに解決する
        var link = DownloadLink().Match(mail?.Text ?? "").Value;
        await Assert.That(link).IsNotEmpty();
        var dl = await Request.GetAsync(link);
        await Assert.That(dl.Status).IsEqualTo(200);
        await Assert.That(await dl.TextAsync()).IsEqualTo("zip bytes");
        await Assert.That((await Request.GetAsync($"{link}x")).Status).IsEqualTo(404);

        // 決済のあと Stripe が戻す先 (thanks) から注文ページへ
        await Page.GotoAsync(Helpers.SuccessUrl(session));
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "ご購入ありがとうございます" })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Link, new() { Name = "注文ページを開く" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(AppHost.Url + Helpers.OrderPath(mail));
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "ダウンロード" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("支払い済み")).ToBeVisibleAsync();
        // ダウンロード商品だけなら QR は出さない
        await Expect(Page.GetByRole(AriaRole.Img, new() { NameRegex = new Regex("QR コード") })).ToHaveCountAsync(0);
        var fromPage = await Page.GetByRole(AriaRole.Link, new() { Name = "data.zip" }).GetAttributeAsync("href");
        await Assert.That(await (await Request.GetAsync(fromPage!)).TextAsync()).IsEqualTo("zip bytes");

        // Stripe は同じイベントを何度でも送ってくる
        var again = await Helpers.Webhook(Request, paid);
        await Assert.That(await again.TextAsync()).IsEqualTo("already delivered");
        await Assert.That(Side.Mails()).Count().IsEqualTo(2);
        await Assert.That(Side.Posts().Any(p => p.StartsWith("💴", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    [DisplayName("物販: サイズと数量を選んで買い、メールの注文ページの QR をスタッフが読んで受け渡す")]
    public async Task Goods()
    {
        await Page.GotoAsync("/items/sample-tshirt");
        await Page.GetByLabel("M", new() { Exact = true }).FillAsync("2");
        await Page.GetByLabel("L", new() { Exact = true }).FillAsync("1");
        var session = await Helpers.StartCheckout(Page);
        await Assert.That(session["amount_total"]!.GetValue<long>()).IsEqualTo(7500);
        await Helpers.PayByCard(Request, session);

        var mail = Helpers.LastMailTo(Helpers.Buyer.Email);
        await Assert.That(mail?.Subject).Contains("ご注文を承りました");
        await Assert.That(mail?.Text).Contains("見本の T シャツ(M) × 2");
        await Assert.That(mail?.Text).Contains("QR コード");
        await Page.GotoAsync(Helpers.OrderPath(mail));
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "受け取り用の QR コード" })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Img, new() { Name = "受け取り用の QR コード" })).ToBeVisibleAsync();
        var code = await Helpers.CodeOn(Page);
        await Assert.That(code).Matches(new Regex("^[A-Za-z0-9]{12}$"));

        // スタッフ: 番号で開いて受け渡し。二度目は断る
        await Helpers.Login(Page, "staff");
        await Page.GetByRole(AriaRole.Link, new() { NameRegex = new Regex("QR を読む") }).ClickAsync();
        await Page.GetByLabel(new Regex("12 文字の番号")).FillAsync(code);
        await Page.GetByRole(AriaRole.Button, new() { Name = "開く" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"/staff/o/{code}$"));
        await Expect(Page.GetByText("見本の T シャツ(M)")).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "受け取りを記録" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Status)).ToContainTextAsync("受け取りを記録しました");
        await Expect(Page.GetByText(new Regex("受け取り済み"))).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "受け取りを記録" })).ToHaveCountAsync(0);

        // QR の中身 (スタッフ画面の URL) でも同じ注文が開く。取り消すと戻る
        await Page.GotoAsync($"/staff/o/{code}");
        await Page.GetByRole(AriaRole.Button, new() { Name = "受け取りの取り消し" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "受け取りを記録" })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "受け取りを記録" }).ClickAsync();
        await Expect(Page.GetByText(new Regex("受け取り済み"))).ToBeVisibleAsync();

        // 客の注文ページにも受け取り済みと出る
        await Page.GotoAsync(Helpers.OrderPath(mail));
        await Expect(Page.GetByText("受け取り済み").First).ToBeVisibleAsync();
    }

    [Test]
    [DisplayName("チケット: コンビニ払いは入金待ち → 入金で注文ページのメール → 受付で入場。期限切れは終了")]
    public async Task TicketKonbini()
    {
        await Page.GotoAsync("/items/sample-ticket");
        await Page.GetByLabel("一般", new() { Exact = true }).FillAsync("2");
        var session = await Helpers.StartCheckout(Page);
        var unpaid = Side.PatchSession(Helpers.Id(session), new JsonObject
        {
            ["payment_status"] = "unpaid",
            ["payment_method_types"] = new JsonArray("konbini"),
            ["payment_intent"] = "pi_e2e_konbini",
            ["customer_details"] = Helpers.Customer(Helpers.Buyer),
        });
        await Assert.That(await (await Helpers.Webhook(Request, unpaid)).TextAsync()).IsEqualTo("not paid yet");
        await Assert.That(Side.Mails()).IsEmpty();

        // 入金待ちは thanks で「確認が取れ次第」と言う
        await Page.GotoAsync(Helpers.SuccessUrl(session));
        await Expect(Page.GetByText("お支払いの確認が取れ次第")).ToBeVisibleAsync();

        await Helpers.Login(Page);
        await Expect(Page.GetByText(new Regex("入金待ち 1"))).ToBeVisibleAsync();
        await Page.GotoAsync("/admin/orders");
        var row = Page.Locator("li.order", new() { HasText = Helpers.Buyer.Email }).First;
        await Expect(row).ToContainTextAsync("入金待ち");
        await Expect(row).ToContainTextAsync("コンビニ");
        await Expect(Page.GetByText("こちらで取り消す操作はありません")).ToBeVisibleAsync();

        // 入金 → 支払い済みになり、メールが届く
        var paid = Side.PatchSession(Helpers.Id(session), new JsonObject { ["payment_status"] = "paid" });
        await Assert.That(await (await Helpers.Webhook(Request, paid, "checkout.session.async_payment_succeeded")).TextAsync()).IsEqualTo("delivered");
        var mail = Helpers.LastMailTo(Helpers.Buyer.Email);
        await Assert.That(mail?.Text).Contains("見本の入場チケット(一般) × 2");
        await Page.GotoAsync(Helpers.OrderPath(mail));
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "入場用の QR コード" })).ToBeVisibleAsync();
        var code = await Helpers.CodeOn(Page);

        await Helpers.Login(Page, "staff");
        await Page.GotoAsync($"/staff/o/{code}");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "入場" })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "入場を記録" }).ClickAsync();
        await Expect(Page.GetByText(new Regex("入場済み"))).ToBeVisibleAsync();
        await Page.GotoAsync("/staff/list?kind=ticket");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "最近の入場" })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = code })).ToBeVisibleAsync();

        // 別の注文が銀行振込のまま期限切れ → 未入金で終了。メールは送らない
        Side.ClearMails();
        await Page.GotoAsync("/items/sample-ticket");
        await Page.GetByLabel("学生", new() { Exact = true }).FillAsync("1");
        var bank = await Helpers.StartCheckout(Page);
        var bankUnpaid = Side.PatchSession(Helpers.Id(bank), new JsonObject
        {
            ["payment_status"] = "unpaid",
            ["payment_method_types"] = new JsonArray("customer_balance"),
            ["customer_details"] = Helpers.Customer(("bank@example.test", "振込 次郎")),
        });
        await Helpers.Webhook(Request, bankUnpaid);
        await Helpers.Webhook(Request, bankUnpaid, "checkout.session.async_payment_failed");
        await Helpers.Login(Page);
        await Page.GotoAsync("/admin/orders");
        await Expect(Page.Locator("li.order", new() { HasText = "bank@example.test" })).ToContainTextAsync("未入金で終了");
        await Assert.That(Side.Mails()).IsEmpty();
        await Page.GotoAsync("/admin");
        await Expect(Page.GetByText(new Regex(@"入金待ち \d"))).ToHaveCountAsync(0);
    }

    [Test]
    [DisplayName("当日払いの予約: メールとお名前だけで予約し、会場で代金を受けて渡す")]
    public async Task PayAtVenue()
    {
        await Page.GotoAsync("/items/sample-tshirt");
        await Page.GetByLabel("S", new() { Exact = true }).FillAsync("1");
        await Page.GetByText("当日払いで予約する(会場で現金)").ClickAsync();
        await Page.GetByLabel(new Regex("^メールアドレス")).FillAsync("reserve@example.test");
        await Page.GetByLabel("お名前").FillAsync("予約 花子");
        await Page.GetByRole(AriaRole.Button, new() { Name = "当日払いで予約する" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex(@"/orders/[\w-]+\?new=1$"));
        await Expect(Page.GetByRole(AriaRole.Status)).ToContainTextAsync("ご予約を承りました");
        await Expect(Page.GetByText("当日払い・未払い")).ToBeVisibleAsync();
        await Expect(Page.GetByText("現金で ¥2,500 をお支払いください")).ToBeVisibleAsync();
        var code = await Helpers.CodeOn(Page);

        var mail = Helpers.LastMailTo("reserve@example.test");
        await Assert.That(mail?.Subject).Contains("ご予約を承りました");
        await Assert.That(Page.Url).Contains(Helpers.OrderPath(mail));

        await Helpers.Login(Page, "staff");
        await Page.GotoAsync("/staff/list?kind=goods");
        await Expect(Page.GetByText(new Regex("うち当日払いの未払いは合計"))).ToBeVisibleAsync();
        await Page.GotoAsync($"/staff/o/{code}");
        await Expect(Page.GetByText("¥2,500").First).ToBeVisibleAsync();
        // 未払いのまま「受け取りを記録」は出さない
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "受け取りを記録" })).ToHaveCountAsync(0);
        await Page.GetByRole(AriaRole.Button, new() { Name = "代金を受けて受け取り" }).ClickAsync();
        await Expect(Page.GetByText(new Regex("受け取り済み"))).ToBeVisibleAsync();
        await Expect(Page.GetByText("支払い済み")).ToBeVisibleAsync();
    }

    [Test]
    [DisplayName("返金: ダッシュボードで全額を返すと、注文は返金済みになり、ダウンロードできなくなる")]
    public async Task Refund()
    {
        await Page.GotoAsync("/items/e2e-paid");
        var session = await Helpers.StartCheckout(Page);
        var paid = Side.PatchSession(Helpers.Id(session), new JsonObject
        {
            ["payment_status"] = "paid",
            ["status"] = "complete",
            ["payment_intent"] = "pi_e2e_refund",
            ["customer_details"] = Helpers.Customer(Helpers.Buyer),
        });
        await Assert.That(await (await Helpers.Webhook(Request, paid)).TextAsync()).IsEqualTo("delivered");
        var mail = Helpers.LastMailTo(Helpers.Buyer.Email);
        var link = DownloadLink().Match(mail?.Text ?? "").Value;
        await Assert.That((await Request.GetAsync(link)).Status).IsEqualTo(200);

        var charge = new JsonObject
        {
            ["object"] = "charge",
            ["id"] = "ch_e2e_refund",
            ["payment_intent"] = "pi_e2e_refund",
            ["amount"] = 500,
            ["amount_refunded"] = 500,
            ["refunded"] = true,
        };
        Side.PutObject("/v1/charges/ch_e2e_refund", charge);
        var res = await Helpers.Webhook(Request, charge, type: "charge.refunded");
        await Assert.That(await res.TextAsync()).IsEqualTo("refunded");
        await Assert.That((await Request.GetAsync(link)).Status).IsEqualTo(404);
        await Page.GotoAsync(Helpers.OrderPath(mail));
        await Expect(Page.GetByText("返金済み")).ToBeVisibleAsync();
        await Assert.That(Side.Posts().Any(p => p.StartsWith("↩️", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    [DisplayName("知らない注文の決済は 200 で止め、店に知らせる")]
    public async Task UnknownOrder()
    {
        var res = await Helpers.Webhook(Request, new JsonObject
        {
            ["id"] = "cs_test_ghost",
            ["payment_status"] = "paid",
            ["customer_details"] = Helpers.Customer(Helpers.Buyer),
            ["metadata"] = new JsonObject { ["order"] = "999999" },
        });
        await Assert.That(res.Status).IsEqualTo(200);
        await Assert.That(await res.TextAsync()).IsEqualTo("unresolvable session");
        await Assert.That(Side.Mails()).IsEmpty();
        await Assert.That(Side.Posts().Any(p => p.StartsWith("🚨", StringComparison.Ordinal))).IsTrue();
    }

    [GeneratedRegex(@"http://127\.0\.0\.1:4173/dl/[^\s""<>]+")]
    private static partial Regex DownloadLink();
}

/// <summary>当日販売 (スタッフ)</summary>
[NotInParallel(Serial)]
[RetryOnCi]
public class SellTests : E2ETest
{
    [Test]
    [DisplayName("現金: まとめて選んで記録すると、支払い済み・受け渡し済みの注文になる")]
    public async Task Cash()
    {
        await Helpers.Login(Page, "staff");
        await Page.GotoAsync("/staff/sell");
        var shirt = Page.Locator("fieldset", new() { HasText = "見本の T シャツ" });
        await shirt.GetByLabel("M", new() { Exact = true }).FillAsync("1");
        var ticket = Page.Locator("fieldset", new() { HasText = "見本の入場チケット" });
        await ticket.GetByLabel("一般", new() { Exact = true }).FillAsync("2");
        await Expect(Page.GetByText("合計 ¥4,500")).ToBeVisibleAsync();
        // ダウンロード商品は会場では売らない
        await Expect(Page.Locator("fieldset", new() { HasText = "見本のダウンロード商品" })).ToHaveCountAsync(0);
        await Page.GetByRole(AriaRole.Button, new() { Name = "現金で会計" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex(@"/staff/o/\w+\?sold=1$"));
        await Expect(Page.GetByRole(AriaRole.Status)).ToContainTextAsync("会計を記録しました");
        await Expect(Page.GetByText("支払い済み")).ToBeVisibleAsync();
        await Expect(Page.GetByText(new Regex("受け取り済み"))).ToBeVisibleAsync();

        await Helpers.Login(Page);
        await Page.GotoAsync("/admin/orders");
        await Expect(Page.Locator("li.order", new() { HasText = "会場で販売" }).First).ToContainTextAsync("¥4,500");
    }

    [Test]
    [DisplayName("Square: 会計待ちで Square POS の URL を出し、戻ってきたら済ませる")]
    public async Task Square()
    {
        await Helpers.Login(Page, "staff");
        await Page.GotoAsync("/staff/sell");
        // 画面は Square POS (intent: の URL) を開こうとするが、ブラウザには無いので何も起きない
        await Page.Locator("fieldset", new() { HasText = "見本の入場チケット" }).GetByLabel("学生", new() { Exact = true }).FillAsync("1");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Square で会計" }).ClickAsync();
        var open = Page.GetByRole(AriaRole.Link, new() { Name = "Square POS を開く" });
        await Expect(open).ToBeVisibleAsync();
        var href = await open.GetAttributeAsync("href") ?? "";
        await Assert.That(href).Contains("i.com.squareup.pos.TOTAL_AMOUNT=1000;");
        await Assert.That(href).Contains("S.com.squareup.pos.CLIENT_ID=sq0idp-e2e;");
        // 「番号.1 回きりの値」。番号だけでは済まない (docs/saas.md の「PR 9」)
        var metadata = Regex.Match(href, @"REQUEST_METADATA=([\w-]+\.[\w-]+);").Groups[1].Value;
        var code = metadata.Split('.')[0];

        // 取り消して戻ってきたとき
        await Page.GotoAsync("/staff/square?com.squareup.pos.ERROR_DESCRIPTION=取り消し");
        await Expect(Page.GetByRole(AriaRole.Alert)).ToContainTextAsync("取り消し");
        await Page.GotoAsync($"/staff/square?com.squareup.pos.CLIENT_TRANSACTION_ID=tx1&com.squareup.pos.REQUEST_METADATA={code}");
        await Expect(Page.GetByRole(AriaRole.Alert)).ToContainTextAsync("見つかりません");
        // 会計が済んで戻ってきたとき
        await Page.GotoAsync($"/staff/square?com.squareup.pos.CLIENT_TRANSACTION_ID=tx1&com.squareup.pos.REQUEST_METADATA={metadata}");
        await Expect(Page.GetByRole(AriaRole.Status)).ToContainTextAsync("会計を記録しました");
        await Page.GotoAsync($"/staff/o/{code}");
        await Expect(Page.GetByText("支払い済み")).ToBeVisibleAsync();
        await Expect(Page.GetByText("Square")).ToBeVisibleAsync();
    }
}

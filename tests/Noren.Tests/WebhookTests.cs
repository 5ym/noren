using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Noren.Data;
using Noren.Domain;
using Noren.Services;

namespace Noren.Tests;

/// <summary>送ったメールを溜める偽の送信。Fail を立てると送れなかったことにする。</summary>
sealed class Outbox : IMailSender
{
    readonly Lock gate = new();
    public List<MailMessage> Sent { get; } = [];
    public bool Fail { get; set; }

    public Task Send(MailMessage message, CancellationToken ct = default)
    {
        if (Fail) throw new IOException("SMTP down");
        lock (gate) Sent.Add(message);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Stripe が付けるのと同じ Stripe-Signature ヘッダ (t=<秒>,v1=<HMAC-SHA256 の 16 進>)。
/// 確かめる側 (アプリの StripeSignature) とは別に、作る側はここで仕様どおりに自前で組む
/// </summary>
static class StripeHeader
{
    public static string V1(string payload, string secret, long t) =>
        Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret),
            System.Text.Encoding.UTF8.GetBytes($"{t.ToString(System.Globalization.CultureInfo.InvariantCulture)}.{payload}")));

    public static string Sign(string payload, string secret, long? t = null)
    {
        var ts = t ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return $"t={ts.ToString(System.Globalization.CultureInfo.InvariantCulture)},v1={V1(payload, secret, ts)}";
    }
}

/// <summary>呼ばれない前提の HttpClient の作り手 (通知先も Stripe も向けていない)。</summary>
sealed class NoHttp : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new();
}

/// <summary>Stripe からの Webhook・Stripe を通さない予約・ダウンロード (SvelteKit のアプリの orders.test から移した)。</summary>
[TestClass]
public class WebhookTests
{
    const string Origin = "https://shop.example.test";
    const string Secret = "whsec_test_secret";

    sealed class Shop : IDisposable
    {
        public Fixture F { get; } = new();
        public Outbox Outbox { get; } = new();
        public Webhook Webhook { get; }
        public Checkout Checkout { get; }
        public Downloads Downloads { get; }

        public Shop(IHttpClientFactory? stripeHttp = null)
        {
            var http = new NoHttp();
            var stripe = new StripeApi(stripeHttp ?? http);
            var notifier = new Notifier(http, NullLogger<Notifier>.Instance);
            var deliverer = new Deliverer(F.Settings, F.Products, Outbox);
            Webhook = new Webhook(F.Orders, stripe, new StripePlatform(stripeHttp ?? http), deliverer, notifier, NullLogger<Webhook>.Instance);
            Checkout = new Checkout(F.Orders, new ShopStripe(stripe, saas: false, feeBp: 0), F.Settings, deliverer, notifier, NullLogger<Checkout>.Instance);
            Downloads = new Downloads(F.Orders, F.Products);
        }

        public ProductView View(string slug) => F.Products.Get(slug)!;

        public List<Orders.NewItem> Items(string slug, Dictionary<string, string>? fields = null) =>
            Selection.FromProductForm(k => fields?.GetValueOrDefault(k), View(slug));

        /// <summary>Checkout を作ったときと同じ形の注文 (決済前) と、それに付く Session の骨</summary>
        public (Order Order, Func<Dictionary<string, object?>?, Dictionary<string, object?>> Session) Open(List<Orders.NewItem> items, string sessionId)
        {
            var order = F.Orders.Create(new() { Channel = Channel.Online, Method = "stripe", Status = Status.Open, Items = items });
            F.Orders.AttachSession(order.Id, sessionId);
            Dictionary<string, object?> Session(Dictionary<string, object?>? overrides)
            {
                var s = new Dictionary<string, object?>
                {
                    ["object"] = "checkout.session",
                    ["id"] = sessionId,
                    ["payment_status"] = "paid",
                    ["amount_total"] = order.Amount,
                    ["currency"] = "jpy",
                    ["payment_method_types"] = new[] { "card" },
                    ["customer_details"] = new Dictionary<string, object?> { ["email"] = "buyer@example.test", ["name"] = "購入 太郎" },
                    ["metadata"] = new Dictionary<string, object?> { ["order"] = order.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), ["origin"] = Origin },
                };
                foreach (var (k, v) in overrides ?? []) s[k] = v;
                return s;
            }
            return (order, Session);
        }

        public Task<(int Status, string Body)> Event(Dictionary<string, object?> session, string type = "checkout.session.completed")
        {
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = $"evt_{Guid.NewGuid():N}",
                ["object"] = "event",
                ["type"] = type,
                ["data"] = new Dictionary<string, object?> { ["object"] = session },
            });
            return Webhook.Handle(payload, StripeHeader.Sign(payload, Secret), Origin);
        }

        public void Dispose() => F.Dispose();
    }

    static async Task<Shop> Ready(IHttpClientFactory? stripeHttp = null)
    {
        var s = new Shop(stripeHttp);
        var p = s.F.Products;
        p.Create("o-dl", "資料", "800", null);
        await p.SaveFile("o-dl", "guide.pdf", new MemoryStream("pdf bytes"u8.ToArray()), default);
        p.Create("o-shirt", "シャツ", "2000", Kind.Goods);
        p.AddVariants("o-shirt", "S\nM");
        p.Create("o-pin", "バッジ", "300", Kind.Goods);
        p.Create("o-ticket", "入場券", "1000", Kind.Ticket);
        p.Create("o-free", "無料の資料", "0", null);
        await p.SaveFile("o-free", "free.txt", new MemoryStream("free"u8.ToArray()), default);
        using var c = s.F.Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE product SET payOnSite = 1 WHERE slug IN ('o-shirt', 'o-ticket')";
        cmd.ExecuteNonQuery();
        return s;
    }

    [TestMethod]
    public async Task 署名が無い_合わないものは400()
    {
        using var s = await Ready();
        Assert.AreEqual(400, (await s.Webhook.Handle("{}", null, Origin)).Status);
        Assert.AreEqual(400, (await s.Webhook.Handle("{}", "t=1,v1=x", Origin)).Status);
        Assert.AreEqual(400, (await s.Webhook.Handle("{}", "garbage", Origin)).Status);
        // 別の秘密で付けた署名
        Assert.AreEqual(400, (await s.Webhook.Handle("{}", StripeHeader.Sign("{}", "whsec_other"), Origin)).Status);
    }

    [TestMethod]
    public async Task 正しい署名は通り_本文を書き換えると通らない()
    {
        using var s = await Ready();
        const string payload = """{"id":"evt_1","object":"event","type":"customer.created","data":{"object":{}}}""";
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = StripeHeader.Sign(payload, Secret, t);
        // 署名が合えば中身を読む (扱わない種類なので ignored)
        Assert.AreEqual((200, "ignored"), await s.Webhook.Handle(payload, header, Origin));
        // 同じ署名で本文の 1 文字を変えたもの
        var tampered = payload.Replace("customer.created", "checkout.session.completed", StringComparison.Ordinal);
        Assert.AreEqual((400, "invalid signature"), await s.Webhook.Handle(tampered, header, Origin));
        // 署名の 16 進の 1 文字を変えたもの
        var flipped = header[..^1] + (header[^1] == '0' ? '1' : '0');
        Assert.AreEqual((400, "invalid signature"), await s.Webhook.Handle(payload, flipped, Origin));
        // 秘密を入れ替えている途中は v1 が 2 つ並ぶ。どちらかが合えば通す
        var rotated = $"t={t},v1={StripeHeader.V1(payload, "whsec_old", t)},v1={StripeHeader.V1(payload, Secret, t)}";
        Assert.AreEqual((200, "ignored"), await s.Webhook.Handle(payload, rotated, Origin));
    }

    [TestMethod]
    public async Task 古い署名は通らない_許容幅は300秒()
    {
        using var s = await Ready();
        const string payload = """{"id":"evt_2","object":"event","type":"customer.created","data":{"object":{}}}""";
        var header = StripeHeader.Sign(payload, Secret, 1_000_000);
        Assert.AreEqual((400, "invalid signature"), await s.Webhook.Handle(payload, header, Origin, utcNow: 1_000_000 + Webhook.ToleranceSeconds + 1));
        Assert.AreEqual((200, "ignored"), await s.Webhook.Handle(payload, header, Origin, utcNow: 1_000_000 + Webhook.ToleranceSeconds - 1));
        // 時計を渡さなければ今の時刻で比べる (1970 年の署名は古い)
        Assert.AreEqual((400, "invalid signature"), await s.Webhook.Handle(payload, header, Origin));
    }

    [TestMethod]
    public async Task カード_支払い済みにして客と店にメール_二度目は送らない()
    {
        using var s = await Ready();
        var (order, session) = s.Open(s.Items("o-dl"), "cs_test_card");
        Assert.AreEqual((200, "delivered"), await s.Event(session(null)));
        var after = s.F.Orders.ById(order.Id)!;
        Assert.AreEqual(Status.Paid, after.Status);
        Assert.AreEqual("card", after.Method);
        Assert.AreEqual("buyer@example.test", after.Email);
        Assert.IsNotNull(after.MailedAt);
        var buyer = s.Outbox.Sent[0];
        var shop = s.Outbox.Sent[1];
        Assert.AreEqual("buyer@example.test", buyer.To);
        Assert.Contains("資料 をお送りします", buyer.Subject);
        Assert.AreEqual("guide.pdf", Join.Of(buyer.Attachments!.Select(a => a.FileName)));
        Assert.Contains($"{Origin}/orders/{order.Token}", buyer.Text);
        Assert.Contains($"{Origin}/dl/{order.Token}/o-dl/guide.pdf", buyer.Text);
        Assert.AreEqual("shop@example.test", shop.To);
        Assert.Contains("cs_test_card", shop.Text);

        Assert.AreEqual((200, "already delivered"), await s.Event(session(null)));
        Assert.AreEqual(2, s.Outbox.Sent.Count);
    }

    [TestMethod]
    public async Task 物販_メールには注文ページのリンクとQRの案内()
    {
        using var s = await Ready();
        var m = s.View("o-shirt").Variants[1];
        var (order, session) = s.Open(s.Items("o-shirt", new() { [$"qty-{m.Id}"] = "2" }), "cs_test_goods");
        Assert.AreEqual("delivered", (await s.Event(session(null))).Body);
        var mail = s.Outbox.Sent[0];
        Assert.Contains("ご注文を承りました", mail.Subject);
        Assert.IsEmpty(mail.Attachments ?? []);
        Assert.Contains("QR コード", mail.Text);
        Assert.Contains("シャツ(M) × 2", mail.Text);
        Assert.IsTrue(s.F.Orders.AwaitingHand(Kind.Goods).Any(x => x.Id == order.Id));
    }

    [TestMethod]
    public async Task コンビニ_入金待ちで記録し入金で納品_決済画面のまま失効したものは一覧に出さない()
    {
        using var s = await Ready();
        var before = s.F.Orders.CountPending();
        var (order, session) = s.Open(s.Items("o-ticket"), "cs_test_konbini");
        var unpaid = new Dictionary<string, object?> { ["payment_status"] = "unpaid", ["payment_method_types"] = new[] { "konbini" } };
        Assert.AreEqual((200, "not paid yet"), await s.Event(session(unpaid)));
        var pending = s.F.Orders.ById(order.Id)!;
        Assert.AreEqual(Status.Pending, pending.Status);
        Assert.AreEqual("konbini", pending.Method);
        Assert.AreEqual(before + 1, s.F.Orders.CountPending());
        Assert.IsEmpty(s.Outbox.Sent);
        // 入金待ちは会場で渡せない
        Assert.IsFalse(s.F.Orders.Hand(order.Id, "受付"));

        var paid = new Dictionary<string, object?> { ["payment_method_types"] = new[] { "konbini" } };
        Assert.AreEqual("delivered", (await s.Event(session(paid), "checkout.session.async_payment_succeeded")).Body);
        Assert.AreEqual(Status.Paid, s.F.Orders.ById(order.Id)!.Status);
        Assert.AreEqual(2, s.Outbox.Sent.Count);
        // 支払い済みのあとに失効が来ても戻らない
        await s.Event(session(null), "checkout.session.expired");
        Assert.AreEqual(Status.Paid, s.F.Orders.ById(order.Id)!.Status);

        // 別の注文は入金されずに終わる
        var bank = s.Open(s.Items("o-ticket"), "cs_test_bank");
        await s.Event(bank.Session(new() { ["payment_status"] = "unpaid", ["payment_method_types"] = new[] { "customer_balance" } }));
        Assert.AreEqual("failed", (await s.Event(bank.Session(null), "checkout.session.async_payment_failed")).Body);
        Assert.AreEqual(Status.Failed, s.F.Orders.ById(bank.Order.Id)!.Status);
        Assert.IsTrue(s.F.Orders.List().Any(o => o.Id == bank.Order.Id));

        // 決済画面を開いただけで失効
        var open = s.Open(s.Items("o-ticket"), "cs_test_open");
        await s.Event(open.Session(null), "checkout.session.expired");
        Assert.AreEqual(Status.Expired, s.F.Orders.ById(open.Order.Id)!.Status);
        Assert.IsFalse(s.F.Orders.List().Any(o => o.Id == open.Order.Id));
    }

    [TestMethod]
    public async Task 注文の見つからない決済は200で止める()
    {
        using var s = await Ready();
        var ghost = new Dictionary<string, object?>
        {
            ["id"] = "cs_test_ghost",
            ["payment_status"] = "paid",
            ["customer_details"] = new Dictionary<string, object?> { ["email"] = "x@example.test" },
            ["metadata"] = new Dictionary<string, object?> { ["order"] = "999999" },
        };
        Assert.AreEqual((200, "unresolvable session"), await s.Event(ghost));
        Assert.IsNull(s.F.Orders.BySession("cs_test_ghost"));
        // 払われずに終わった注文の無い Session (URL を渡す前に作り直した など) は、知らせずに捨てる
        Assert.AreEqual((200, "unknown session"), await s.Event(ghost, "checkout.session.expired"));
        Assert.AreEqual((200, "unknown session"), await s.Event(ghost, "checkout.session.async_payment_failed"));
    }

    [TestMethod]
    public async Task メールが送れなければ500で送る権利を戻し_次の再送で送れる()
    {
        using var s = await Ready();
        var (order, session) = s.Open(s.Items("o-pin"), "cs_test_retry");
        s.Outbox.Fail = true;
        Assert.AreEqual((500, "delivery failed"), await s.Event(session(null)));
        Assert.IsNull(s.F.Orders.ById(order.Id)!.MailedAt);
        s.Outbox.Fail = false;
        Assert.AreEqual("delivered", (await s.Event(session(null))).Body);
    }

    [TestMethod]
    public async Task 同じイベントが同時に2回届いてもメールは1回()
    {
        using var s = await Ready();
        var (_, session) = s.Open(s.Items("o-pin"), "cs_test_concurrent");
        var results = await Task.WhenAll(Task.Run(() => s.Event(session(null))), Task.Run(() => s.Event(session(null))));
        Assert.AreEqual("already delivered,delivered", Join.Of(results.Select(r => r.Body).Order(StringComparer.Ordinal)));
        Assert.AreEqual(1, s.Outbox.Sent.Count(m => m.To == "buyer@example.test"));
    }

    [TestMethod]
    public async Task 当日払いの予約は未払いで記録し_注文ページのリンクを送る()
    {
        using var s = await Ready();
        var v = s.View("o-shirt").Variants[0];
        var o = await s.Checkout.Reserve(s.View("o-shirt"), s.Items("o-shirt", new() { [$"qty-{v.Id}"] = "1" }), ("r@example.test", "予約 花子"), Origin);
        Assert.AreEqual(Status.Unpaid, o.Status);
        Assert.AreEqual("cash", o.Method);
        Assert.Contains("ご予約を承りました", s.Outbox.Sent[0].Subject);
        Assert.Contains("現金で ¥2,000", s.Outbox.Sent[0].Text);
        Assert.Contains($"/orders/{o.Token}", s.Outbox.Sent[0].Text);
        Assert.IsNotNull(s.F.Orders.ById(o.Id)!.MailedAt);
    }

    [TestMethod]
    public async Task saasは店への控えを送らない()
    {
        using var s = await Ready();
        // saas の店 (正式な origin がある)。店の問い合わせ先は確かめていないので送らない (docs/saas.md の「PR 16」)
        var saas = new Deliverer(s.F.Settings, s.F.Products, s.Outbox, new ShopContext("x", s.F.Db, Path.Combine(s.F.Dir, "products"), Origin));
        var v = s.View("o-shirt").Variants[0];
        var o = s.F.Orders.Create(new() { Channel = Channel.Online, Method = "cash", Status = Status.Unpaid, Email = "r@example.test", Name = "予約 花子", Items = s.Items("o-shirt", new() { [$"qty-{v.Id}"] = "1" }) });
        await saas.Deliver(o, Origin);
        Assert.AreEqual(1, s.Outbox.Sent.Count);
        Assert.AreEqual("r@example.test", s.Outbox.Sent[0].To);
        // single は今のとおり店にも送る
        await new Deliverer(s.F.Settings, s.F.Products, s.Outbox).Deliver(o, Origin);
        Assert.AreEqual(3, s.Outbox.Sent.Count);
    }

    [TestMethod]
    public async Task 当日払いを受けない商品は予約できない_無料は申し込める()
    {
        using var s = await Ready();
        await Assert.ThrowsAsync<SelectionException>(() => s.Checkout.Reserve(s.View("o-pin"), s.Items("o-pin"), ("r@example.test", "x"), Origin));
        await Assert.ThrowsAsync<SelectionException>(() => s.Checkout.Reserve(s.View("o-dl"), s.Items("o-dl"), ("r@example.test", "x"), Origin));
        var o = await s.Checkout.Reserve(s.View("o-free"), s.Items("o-free"), ("f@example.test", "無料 太郎"), Origin);
        Assert.AreEqual(Status.Paid, o.Status);
        Assert.AreEqual("free", o.Method);
        Assert.AreEqual(0, o.Amount);
        Assert.AreEqual("free.txt", Join.Of(s.Outbox.Sent[0].Attachments!.Select(a => a.FileName)));
    }

    [TestMethod]
    public async Task メールが送れなくても予約は残る()
    {
        using var s = await Ready();
        s.Outbox.Fail = true;
        var o = await s.Checkout.Reserve(s.View("o-ticket"), s.Items("o-ticket"), ("r@example.test", "x"), Origin);
        var saved = s.F.Orders.ById(o.Id)!;
        Assert.AreEqual(Status.Unpaid, saved.Status);
        Assert.IsNull(saved.MailedAt);
    }

    [TestMethod]
    public async Task 同じアドレスの予約は1時間に5件まで()
    {
        using var s = await Ready();
        Task<Order> Once() => s.Checkout.Reserve(s.View("o-ticket"), s.Items("o-ticket"), ("Flood@Example.test", "x"), Origin);
        for (var i = 0; i < 5; i++) await Once();
        Assert.Contains("予約が続いています", (await Assert.ThrowsAsync<SelectionException>(Once)).Message);
    }

    [TestMethod]
    public async Task ダウンロードは支払い済みの注文のその商品のファイルだけ_期限は支払った日から()
    {
        using var s = await Ready();
        var items = s.Items("o-dl");
        var paid = s.F.Orders.Create(new() { Channel = Channel.Online, Method = "card", Status = Status.Paid, Email = "d@example.test", Items = items });
        Assert.IsNotNull(s.Downloads.Resolve(paid.Token, "o-dl", "guide.pdf").Path);
        Assert.AreEqual(((string?)null, 404), s.Downloads.Resolve(paid.Token, "o-dl", "nope.pdf"));
        Assert.AreEqual(((string?)null, 404), s.Downloads.Resolve(paid.Token, "o-free", "free.txt"));
        Assert.AreEqual(((string?)null, 404), s.Downloads.Resolve("nope", "o-dl", "guide.pdf"));
        // ほかの商品のフォルダへ出ようとする名前
        Assert.AreEqual(((string?)null, 404), s.Downloads.Resolve(paid.Token, "o-dl", "../../o-free/files/free.txt"));
        var pending = s.F.Orders.Create(new() { Channel = Channel.Online, Method = "konbini", Status = Status.Pending, Email = "d@example.test", Items = items });
        Assert.AreEqual(((string?)null, 404), s.Downloads.Resolve(pending.Token, "o-dl", "guide.pdf"));
        using (var c = s.F.Db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE purchase SET paidAt = $t WHERE id = $id";
            cmd.Parameters.AddWithValue("$t", Clock.Now() - (31L * 86_400_000));
            cmd.Parameters.AddWithValue("$id", paid.Id);
            cmd.ExecuteNonQuery();
        }
        Assert.AreEqual(((string?)null, 410), s.Downloads.Resolve(paid.Token, "o-dl", "guide.pdf"));
    }

    [TestMethod]
    public void PUBLIC_URLがあればリンクのoriginはリクエストのHostではなくそれ()
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("evil.example");
        Assert.AreEqual("https://evil.example", Site.Origin(http.Request, null));
        Assert.AreEqual("https://shop.example.test", Site.Origin(http.Request, "https://shop.example.test/"));
    }

    [TestMethod]
    public void ダウンロードのファイル名はRFC5987の形()
    {
        Assert.AreEqual("attachment; filename*=UTF-8''%E8%A6%8B%E6%9C%AC%20(1).zip", Endpoints.PublicEndpoints.ContentDisposition("見本 (1).zip"));
    }

    // ---- 注文の引き方 (docs/saas.md の「第 1 段」) ----

    [TestMethod]
    public async Task 番号だけ書き写した別のSessionでは注文は進まない()
    {
        using var s = await Ready();
        var (order, session) = s.Open(s.Items("o-dl"), "cs_test_real");
        // 同じ Stripe のアカウントで作られた別の Checkout が、metadata の番号だけ同じにしてある
        var copy = session(new() { ["id"] = "cs_test_copy" });
        Assert.AreEqual((200, "unresolvable session"), await s.Event(copy));
        Assert.AreEqual(Status.Open, s.F.Orders.ById(order.Id)!.Status);
        Assert.IsEmpty(s.Outbox.Sent);
    }

    [TestMethod]
    public async Task 金額の合わない決済では納品せず_状態も進めない()
    {
        using var s = await Ready();
        var (order, session) = s.Open(s.Items("o-dl"), "cs_test_cheap");
        Assert.AreEqual((200, "amount mismatch"), await s.Event(session(new() { ["amount_total"] = 1L })));
        Assert.AreEqual((200, "amount mismatch"), await s.Event(session(new() { ["amount_total"] = null })));
        var after = s.F.Orders.ById(order.Id)!;
        Assert.AreEqual(Status.Open, after.Status);
        Assert.IsNull(after.PaidAt);
        Assert.AreEqual(((string?)null, 404), s.Downloads.Resolve(after.Token, "o-dl", "guide.pdf"));
        Assert.IsEmpty(s.Outbox.Sent);
        // 円でない決済 (客の通貨に換算された) も進めない
        Assert.AreEqual((200, "amount mismatch"), await s.Event(session(new() { ["currency"] = "usd" })));
        // 正しい金額なら通る
        Assert.AreEqual((200, "delivered"), await s.Event(session(null)));
    }

    [TestMethod]
    public async Task 金額の合わないコンビニ払いは入金待ちにもならない()
    {
        using var s = await Ready();
        var (order, session) = s.Open(s.Items("o-dl"), "cs_test_konbini_cheap");
        var unpaid = session(new() { ["payment_status"] = "unpaid", ["payment_method_types"] = new[] { "konbini" }, ["amount_total"] = 1L });
        Assert.AreEqual((200, "amount mismatch"), await s.Event(unpaid));
        Assert.AreEqual(Status.Open, s.F.Orders.ById(order.Id)!.Status);
    }

    [TestMethod]
    public async Task Checkoutは注文にSessionIDを書いてからURLを返す()
    {
        var created = """{"id":"cs_test_created","url":"https://checkout.stripe.test/pay"}""";
        var stripe = new FakeStripe().On("/v1/checkout/sessions", created);
        using var s = await Ready(stripe);
        var url = await s.Checkout.Start(s.View("o-dl"), s.Items("o-dl"), Origin);
        Assert.AreEqual("https://checkout.stripe.test/pay", url);
        Assert.IsNotNull(s.F.Orders.BySession("cs_test_created"));
        // 客の通貨への換算を切る (換算されると Webhook で円の金額を照らせない)
        Assert.Contains("adaptive_pricing%5Benabled%5D=false", stripe.LastBody!);
    }

    [TestMethod]
    public void 管理画面のStripeへのリンクはテストのキーならtestの側を開く()
    {
        Assert.AreEqual("https://dashboard.stripe.com/test/payments/pi_1", StripeApi.DashboardUrl("pi_1", "sk_test_x"));
        Assert.AreEqual("https://dashboard.stripe.com/test/payments/pi_1", StripeApi.DashboardUrl("pi_1", "rk_test_x"));
        Assert.AreEqual("https://dashboard.stripe.com/payments/pi_1", StripeApi.DashboardUrl("pi_1", "sk_live_x"));
        Assert.IsNull(StripeApi.DashboardUrl(null, "sk_live_x"));
    }

    // ---- 返金 ----

    /// <summary>Stripe の GET に、パスと問い合わせごとに決まった JSON を返す偽物。無いパスは 404</summary>
    sealed class FakeStripe : HttpMessageHandler, IHttpClientFactory
    {
        readonly Dictionary<string, (System.Net.HttpStatusCode Status, string Body)> answers = [];

        public FakeStripe On(string pathAndQuery, string json, System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK)
        {
            answers[pathAndQuery] = (status, json);
            return this;
        }

        public FakeStripe Charge(string id, string paymentIntent, long refunded, long amount) =>
            On($"/v1/charges/{id}", JsonSerializer.Serialize(new { id, @object = "charge", payment_intent = paymentIntent, amount, amount_refunded = refunded, refunded = refunded >= amount }));

        readonly Dictionary<string, Queue<string>> sequences = [];

        /// <summary>同じパスに、呼ばれるたびに次の JSON を返す (最後のものはそのあとも返す)</summary>
        public FakeStripe Sequence(string pathAndQuery, params string[] jsons)
        {
            sequences[pathAndQuery] = new Queue<string>(jsons);
            return this;
        }

        public static string ChargeJson(string id, string paymentIntent, long refunded, long amount) =>
            JsonSerializer.Serialize(new { id, @object = "charge", payment_intent = paymentIntent, amount, amount_refunded = refunded, refunded = refunded >= amount });

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        /// <summary>最後に送られた本文 (Checkout Session の作成の欄を見る)</summary>
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null) LastBody = await request.Content.ReadAsStringAsync(ct);
            if (sequences.TryGetValue(request.RequestUri!.PathAndQuery, out var q))
                On(request.RequestUri.PathAndQuery, q.Count > 1 ? q.Dequeue() : q.Peek());
            var (status, body) = answers.TryGetValue(request.RequestUri!.PathAndQuery, out var a)
                ? a
                : (System.Net.HttpStatusCode.NotFound, """{"error":{"message":"No such object"}}""");
            return new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>カードで払い済みにした注文 (PaymentIntent つき)</summary>
    static async Task<Order> PaidByCard(Shop s, string slug, string paymentIntent)
    {
        var (order, session) = s.Open(s.Items(slug), $"cs_test_{paymentIntent}");
        Assert.AreEqual((200, "delivered"), await s.Event(session(new() { ["payment_intent"] = paymentIntent })));
        return s.F.Orders.ById(order.Id)!;
    }

    /// <summary>イベントの本文。Stripe から取り直すので、本文には嘘の値を入れておく</summary>
    static Dictionary<string, object?> ChargeEvent(string chargeId) => new()
    {
        ["object"] = "charge",
        ["id"] = chargeId,
        ["payment_intent"] = "pi_forged",
        ["amount_refunded"] = 999_999L,
    };

    [TestMethod]
    public async Task 全額の返金で返金済みになり_ダウンロードも受け渡しも止まる_二度来ても同じ()
    {
        var stripe = new FakeStripe();
        using var s = await Ready(stripe);
        var order = await PaidByCard(s, "o-dl", "pi_full");
        Assert.AreEqual("pi_full", order.PaymentIntentId);
        Assert.IsNotNull(s.Downloads.Resolve(order.Token, "o-dl", "guide.pdf").Path);
        stripe.Charge("ch_full", "pi_full", order.Amount, order.Amount);
        Assert.AreEqual((200, Status.Refunded), await s.Event(ChargeEvent("ch_full"), "charge.refunded"));
        var refunded = s.F.Orders.ById(order.Id)!;
        Assert.AreEqual(Status.Refunded, refunded.Status);
        Assert.AreEqual(((string?)null, 404), s.Downloads.Resolve(order.Token, "o-dl", "guide.pdf"));
        Assert.IsFalse(s.F.Orders.Hand(order.Id, "staff"));
        Assert.AreEqual((200, "already refunded"), await s.Event(ChargeEvent("ch_full"), "charge.refunded"));
        Assert.AreEqual(Status.Refunded, s.F.Orders.ById(order.Id)!.Status);
    }

    [TestMethod]
    public async Task 返金済みのあとに決済のイベントが再送されても返金済みのまま()
    {
        var stripe = new FakeStripe();
        using var s = await Ready(stripe);
        var (order, session) = s.Open(s.Items("o-dl"), "cs_test_resent");
        var paid = session(new() { ["payment_intent"] = "pi_resent" });
        Assert.AreEqual((200, "delivered"), await s.Event(paid));
        stripe.Charge("ch_resent", "pi_resent", order.Amount, order.Amount);
        Assert.AreEqual((200, Status.Refunded), await s.Event(ChargeEvent("ch_resent"), "charge.refunded"));
        await s.Event(paid);
        await s.Event(paid, "checkout.session.async_payment_succeeded");
        var after = s.F.Orders.ById(order.Id)!;
        Assert.AreEqual(Status.Refunded, after.Status);
        Assert.AreEqual(((string?)null, 404), s.Downloads.Resolve(after.Token, "o-dl", "guide.pdf"));
    }

    [TestMethod]
    public async Task 一部の返金では何も変えない()
    {
        var stripe = new FakeStripe();
        using var s = await Ready(stripe);
        var order = await PaidByCard(s, "o-pin", "pi_part");
        stripe.Charge("ch_part", "pi_part", 200, order.Amount);
        Assert.AreEqual((200, "not fully refunded"), await s.Event(ChargeEvent("ch_part"), "charge.refunded"));
        var part = s.F.Orders.ById(order.Id)!;
        Assert.AreEqual(Status.Paid, part.Status);
        // 一部返金では受け渡しを止めない
        Assert.IsTrue(s.F.Orders.Hand(order.Id, "staff"));
    }

    [TestMethod]
    public async Task 返金が失敗したらStripeのSessionで評価し直して支払い済みに戻る()
    {
        var stripe = new FakeStripe();
        using var s = await Ready(stripe);
        var (opened, session) = s.Open(s.Items("o-dl"), "cs_test_pi_fail");
        stripe.On("/v1/checkout/sessions?payment_intent=pi_fail&limit=1", JsonSerializer.Serialize(new { @object = "list", data = new[] { session(new() { ["payment_intent"] = "pi_fail" }) } }));
        Assert.AreEqual((200, "delivered"), await s.Event(session(new() { ["payment_intent"] = "pi_fail" })));
        var order = s.F.Orders.ById(opened.Id)!;
        stripe.Charge("ch_fail", "pi_fail", order.Amount, order.Amount);
        Assert.AreEqual((200, Status.Refunded), await s.Event(ChargeEvent("ch_fail"), "charge.refunded"));
        // 返金が失敗し、Stripe の charge が全額でなくなった。知らせは refund の refund.updated
        stripe.Charge("ch_fail", "pi_fail", 0, order.Amount);
        var refund = new Dictionary<string, object?> { ["object"] = "refund", ["id"] = "re_fail", ["charge"] = "ch_fail", ["status"] = "failed" };
        Assert.AreEqual((200, "unrefunded: already delivered"), await s.Event(refund, "refund.updated"));
        var back = s.F.Orders.ById(order.Id)!;
        Assert.AreEqual(Status.Paid, back.Status);
        Assert.IsNotNull(s.Downloads.Resolve(order.Token, "o-dl", "guide.pdf").Path);
    }

    [TestMethod]
    public async Task 書いている間に返金の状態が変わったら扱い直してStripeの今の状態にする()
    {
        var stripe = new FakeStripe();
        using var s = await Ready(stripe);
        var (opened, session) = s.Open(s.Items("o-dl"), "cs_test_pi_race");
        stripe.On("/v1/checkout/sessions?payment_intent=pi_race&limit=1", JsonSerializer.Serialize(new { @object = "list", data = new[] { session(new() { ["payment_intent"] = "pi_race" }) } }));
        Assert.AreEqual((200, "delivered"), await s.Event(session(new() { ["payment_intent"] = "pi_race" })));
        var order = s.F.Orders.ById(opened.Id)!;
        // 1 回目に取ったときは全額だったが、書いたあとに取り直すと返金が失敗していた (別のプロセスが割り込んだ場合と同じ)
        stripe.Sequence("/v1/charges/ch_race", FakeStripe.ChargeJson("ch_race", "pi_race", order.Amount, order.Amount), FakeStripe.ChargeJson("ch_race", "pi_race", 0, order.Amount));
        Assert.AreEqual((200, "unrefunded: already delivered"), await s.Event(ChargeEvent("ch_race"), "charge.refunded"));
        Assert.AreEqual(Status.Paid, s.F.Orders.ById(order.Id)!.Status);
    }

    [TestMethod]
    public async Task 納品より先に全額の返金が来たらメールを送らない()
    {
        var stripe = new FakeStripe();
        using var s = await Ready(stripe);
        var (order, session) = s.Open(s.Items("o-dl"), "cs_test_early");
        // completed がまだ処理されていない (メールの失敗で再送を待っている) 間に、店が全額を返した
        s.F.Orders.AttachPaymentIntent(order.Id, "pi_early");
        stripe.Charge("ch_early", "pi_early", order.Amount, order.Amount);
        Assert.AreEqual((200, Status.Refunded), await s.Event(ChargeEvent("ch_early"), "charge.refunded"));
        Assert.AreEqual((200, Status.Refunded), await s.Event(session(new() { ["payment_intent"] = "pi_early" })));
        Assert.AreEqual(Status.Refunded, s.F.Orders.ById(order.Id)!.Status);
        Assert.IsEmpty(s.Outbox.Sent);

        // そのあと返金が失敗した。Stripe の Session で評価し直し、支払い済みにして納品する
        stripe.Charge("ch_early", "pi_early", 0, order.Amount);
        stripe.On("/v1/checkout/sessions?payment_intent=pi_early&limit=1", JsonSerializer.Serialize(new { @object = "list", data = new[] { session(new() { ["payment_intent"] = "pi_early" }) } }));
        var refund = new Dictionary<string, object?> { ["object"] = "refund", ["id"] = "re_early", ["charge"] = "ch_early", ["status"] = "failed" };
        Assert.AreEqual((200, "unrefunded: delivered"), await s.Event(refund, "refund.updated"));
        Assert.AreEqual(Status.Paid, s.F.Orders.ById(order.Id)!.Status);
        Assert.IsNotEmpty(s.Outbox.Sent);
    }

    [TestMethod]
    public async Task PaymentIntentを書く前の注文はStripeでSessionを引いて返金する()
    {
        var stripe = new FakeStripe()
            .On("/v1/checkout/sessions?payment_intent=pi_old&limit=1", """{"object":"list","data":[{"id":"cs_test_old","object":"checkout.session","payment_intent":"pi_old"}]}""");
        using var s = await Ready(stripe);
        // 版 2 より前に払われた注文 (paymentIntentId が無い)
        var (order, session) = s.Open(s.Items("o-dl"), "cs_test_old");
        Assert.AreEqual((200, "delivered"), await s.Event(session(null)));
        Assert.IsNull(s.F.Orders.ById(order.Id)!.PaymentIntentId);
        stripe.Charge("ch_old", "pi_old", order.Amount, order.Amount);
        Assert.AreEqual((200, Status.Refunded), await s.Event(ChargeEvent("ch_old"), "charge.refunded"));
        Assert.AreEqual("pi_old", s.F.Orders.ById(order.Id)!.PaymentIntentId);
    }

    [TestMethod]
    public async Task このアプリで作っていない決済の返金は200で捨てる_Stripeに聞けなければ500で再送させる()
    {
        var stripe = new FakeStripe()
            .On("/v1/checkout/sessions?payment_intent=pi_other&limit=1", """{"object":"list","data":[]}""")
            .Charge("ch_other", "pi_other", 100, 100);
        using (var s = await Ready(stripe))
        {
            Assert.AreEqual((200, "unknown payment"), await s.Event(ChargeEvent("ch_other"), "charge.refunded"));
        }
        var down = new FakeStripe().On("/v1/charges/ch_other", "<html>Bad Gateway</html>", System.Net.HttpStatusCode.BadGateway);
        using (var s = await Ready(down))
        {
            Assert.AreEqual((500, "lookup failed"), await s.Event(ChargeEvent("ch_other"), "charge.refunded"));
        }
    }
}

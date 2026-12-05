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
/// アプリは確かめる側を Stripe.net に任せているので、作る側はここで仕様どおりに自前で組む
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

        public Shop()
        {
            var http = new NoHttp();
            var stripe = new StripeApi(http);
            var notifier = new Notifier(http, NullLogger<Notifier>.Instance);
            var deliverer = new Deliverer(F.Settings, F.Products, Outbox);
            Webhook = new Webhook(F.Orders, stripe, deliverer, notifier, NullLogger<Webhook>.Instance);
            Checkout = new Checkout(F.Orders, stripe, deliverer, notifier, NullLogger<Checkout>.Instance);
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

    static async Task<Shop> Ready()
    {
        var s = new Shop();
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

    [Test]
    public async Task 署名が無い_合わないものは400()
    {
        using var s = await Ready();
        await Assert.That((await s.Webhook.Handle("{}", null, Origin)).Status).IsEqualTo(400);
        await Assert.That((await s.Webhook.Handle("{}", "t=1,v1=x", Origin)).Status).IsEqualTo(400);
        await Assert.That((await s.Webhook.Handle("{}", "garbage", Origin)).Status).IsEqualTo(400);
        // 別の秘密で付けた署名
        await Assert.That((await s.Webhook.Handle("{}", StripeHeader.Sign("{}", "whsec_other"), Origin)).Status).IsEqualTo(400);
    }

    [Test]
    public async Task 正しい署名は通り_本文を書き換えると通らない()
    {
        using var s = await Ready();
        const string payload = """{"id":"evt_1","object":"event","type":"customer.created","data":{"object":{}}}""";
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = StripeHeader.Sign(payload, Secret, t);
        // 署名が合えば中身を読む (扱わない種類なので ignored)
        await Assert.That(await s.Webhook.Handle(payload, header, Origin)).IsEqualTo((200, "ignored"));
        // 同じ署名で本文の 1 文字を変えたもの
        var tampered = payload.Replace("customer.created", "checkout.session.completed", StringComparison.Ordinal);
        await Assert.That(await s.Webhook.Handle(tampered, header, Origin)).IsEqualTo((400, "invalid signature"));
        // 署名の 16 進の 1 文字を変えたもの
        var flipped = header[..^1] + (header[^1] == '0' ? '1' : '0');
        await Assert.That(await s.Webhook.Handle(payload, flipped, Origin)).IsEqualTo((400, "invalid signature"));
        // 秘密を入れ替えている途中は v1 が 2 つ並ぶ。どちらかが合えば通す
        var rotated = $"t={t},v1={StripeHeader.V1(payload, "whsec_old", t)},v1={StripeHeader.V1(payload, Secret, t)}";
        await Assert.That(await s.Webhook.Handle(payload, rotated, Origin)).IsEqualTo((200, "ignored"));
    }

    [Test]
    public async Task 古い署名は通らない_許容幅は300秒()
    {
        using var s = await Ready();
        const string payload = """{"id":"evt_2","object":"event","type":"customer.created","data":{"object":{}}}""";
        var header = StripeHeader.Sign(payload, Secret, 1_000_000);
        await Assert.That(await s.Webhook.Handle(payload, header, Origin, utcNow: 1_000_000 + Webhook.ToleranceSeconds + 1)).IsEqualTo((400, "invalid signature"));
        await Assert.That(await s.Webhook.Handle(payload, header, Origin, utcNow: 1_000_000 + Webhook.ToleranceSeconds - 1)).IsEqualTo((200, "ignored"));
        // 時計を渡さなければ今の時刻で比べる (1970 年の署名は古い)
        await Assert.That(await s.Webhook.Handle(payload, header, Origin)).IsEqualTo((400, "invalid signature"));
    }

    [Test]
    public async Task カード_支払い済みにして客と店にメール_二度目は送らない()
    {
        using var s = await Ready();
        var (order, session) = s.Open(s.Items("o-dl"), "cs_test_card");
        await Assert.That(await s.Event(session(null))).IsEqualTo((200, "delivered"));
        var after = s.F.Orders.ById(order.Id)!;
        await Assert.That(after.Status).IsEqualTo(Status.Paid);
        await Assert.That(after.Method).IsEqualTo("card");
        await Assert.That(after.Email).IsEqualTo("buyer@example.test");
        await Assert.That(after.MailedAt).IsNotNull();
        var buyer = s.Outbox.Sent[0];
        var shop = s.Outbox.Sent[1];
        await Assert.That(buyer.To).IsEqualTo("buyer@example.test");
        await Assert.That(buyer.Subject).Contains("資料 をお送りします");
        await Assert.That(Join.Of(buyer.Attachments!.Select(a => a.FileName))).IsEqualTo("guide.pdf");
        await Assert.That(buyer.Text).Contains($"{Origin}/orders/{order.Token}");
        await Assert.That(buyer.Text).Contains($"{Origin}/dl/{order.Token}/o-dl/guide.pdf");
        await Assert.That(shop.To).IsEqualTo("shop@example.test");
        await Assert.That(shop.Text).Contains("cs_test_card");

        await Assert.That(await s.Event(session(null))).IsEqualTo((200, "already delivered"));
        await Assert.That(s.Outbox.Sent.Count).IsEqualTo(2);
    }

    [Test]
    public async Task 物販_メールには注文ページのリンクとQRの案内()
    {
        using var s = await Ready();
        var m = s.View("o-shirt").Variants[1];
        var (order, session) = s.Open(s.Items("o-shirt", new() { [$"qty-{m.Id}"] = "2" }), "cs_test_goods");
        await Assert.That((await s.Event(session(null))).Body).IsEqualTo("delivered");
        var mail = s.Outbox.Sent[0];
        await Assert.That(mail.Subject).Contains("ご注文を承りました");
        await Assert.That(mail.Attachments ?? []).IsEmpty();
        await Assert.That(mail.Text).Contains("QR コード");
        await Assert.That(mail.Text).Contains("シャツ(M) × 2");
        await Assert.That(s.F.Orders.AwaitingHand(Kind.Goods).Any(x => x.Id == order.Id)).IsTrue();
    }

    [Test]
    public async Task コンビニ_入金待ちで記録し入金で納品_決済画面のまま失効したものは一覧に出さない()
    {
        using var s = await Ready();
        var before = s.F.Orders.CountPending();
        var (order, session) = s.Open(s.Items("o-ticket"), "cs_test_konbini");
        var unpaid = new Dictionary<string, object?> { ["payment_status"] = "unpaid", ["payment_method_types"] = new[] { "konbini" } };
        await Assert.That(await s.Event(session(unpaid))).IsEqualTo((200, "not paid yet"));
        var pending = s.F.Orders.ById(order.Id)!;
        await Assert.That(pending.Status).IsEqualTo(Status.Pending);
        await Assert.That(pending.Method).IsEqualTo("konbini");
        await Assert.That(s.F.Orders.CountPending()).IsEqualTo(before + 1);
        await Assert.That(s.Outbox.Sent).IsEmpty();
        // 入金待ちは会場で渡せない
        await Assert.That(s.F.Orders.Hand(order.Id, "受付")).IsFalse();

        var paid = new Dictionary<string, object?> { ["payment_method_types"] = new[] { "konbini" } };
        await Assert.That((await s.Event(session(paid), "checkout.session.async_payment_succeeded")).Body).IsEqualTo("delivered");
        await Assert.That(s.F.Orders.ById(order.Id)!.Status).IsEqualTo(Status.Paid);
        await Assert.That(s.Outbox.Sent.Count).IsEqualTo(2);
        // 支払い済みのあとに失効が来ても戻らない
        await s.Event(session(null), "checkout.session.expired");
        await Assert.That(s.F.Orders.ById(order.Id)!.Status).IsEqualTo(Status.Paid);

        // 別の注文は入金されずに終わる
        var bank = s.Open(s.Items("o-ticket"), "cs_test_bank");
        await s.Event(bank.Session(new() { ["payment_status"] = "unpaid", ["payment_method_types"] = new[] { "customer_balance" } }));
        await Assert.That((await s.Event(bank.Session(null), "checkout.session.async_payment_failed")).Body).IsEqualTo("failed");
        await Assert.That(s.F.Orders.ById(bank.Order.Id)!.Status).IsEqualTo(Status.Failed);
        await Assert.That(s.F.Orders.List().Any(o => o.Id == bank.Order.Id)).IsTrue();

        // 決済画面を開いただけで失効
        var open = s.Open(s.Items("o-ticket"), "cs_test_open");
        await s.Event(open.Session(null), "checkout.session.expired");
        await Assert.That(s.F.Orders.ById(open.Order.Id)!.Status).IsEqualTo(Status.Expired);
        await Assert.That(s.F.Orders.List().Any(o => o.Id == open.Order.Id)).IsFalse();
    }

    [Test]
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
        await Assert.That(await s.Event(ghost)).IsEqualTo((200, "unresolvable session"));
        await Assert.That(s.F.Orders.BySession("cs_test_ghost")).IsNull();
    }

    [Test]
    public async Task メールが送れなければ500で送る権利を戻し_次の再送で送れる()
    {
        using var s = await Ready();
        var (order, session) = s.Open(s.Items("o-pin"), "cs_test_retry");
        s.Outbox.Fail = true;
        await Assert.That(await s.Event(session(null))).IsEqualTo((500, "delivery failed"));
        await Assert.That(s.F.Orders.ById(order.Id)!.MailedAt).IsNull();
        s.Outbox.Fail = false;
        await Assert.That((await s.Event(session(null))).Body).IsEqualTo("delivered");
    }

    [Test]
    public async Task 同じイベントが同時に2回届いてもメールは1回()
    {
        using var s = await Ready();
        var (_, session) = s.Open(s.Items("o-pin"), "cs_test_concurrent");
        var results = await Task.WhenAll(Task.Run(() => s.Event(session(null))), Task.Run(() => s.Event(session(null))));
        await Assert.That(Join.Of(results.Select(r => r.Body).Order(StringComparer.Ordinal))).IsEqualTo("already delivered,delivered");
        await Assert.That(s.Outbox.Sent.Count(m => m.To == "buyer@example.test")).IsEqualTo(1);
    }

    [Test]
    public async Task 当日払いの予約は未払いで記録し_注文ページのリンクを送る()
    {
        using var s = await Ready();
        var v = s.View("o-shirt").Variants[0];
        var o = await s.Checkout.Reserve(s.View("o-shirt"), s.Items("o-shirt", new() { [$"qty-{v.Id}"] = "1" }), ("r@example.test", "予約 花子"), Origin);
        await Assert.That(o.Status).IsEqualTo(Status.Unpaid);
        await Assert.That(o.Method).IsEqualTo("cash");
        await Assert.That(s.Outbox.Sent[0].Subject).Contains("ご予約を承りました");
        await Assert.That(s.Outbox.Sent[0].Text).Contains("現金で ¥2,000");
        await Assert.That(s.Outbox.Sent[0].Text).Contains($"/orders/{o.Token}");
        await Assert.That(s.F.Orders.ById(o.Id)!.MailedAt).IsNotNull();
    }

    [Test]
    public async Task 当日払いを受けない商品は予約できない_無料は申し込める()
    {
        using var s = await Ready();
        await Assert.That(() => s.Checkout.Reserve(s.View("o-pin"), s.Items("o-pin"), ("r@example.test", "x"), Origin)).Throws<SelectionException>();
        await Assert.That(() => s.Checkout.Reserve(s.View("o-dl"), s.Items("o-dl"), ("r@example.test", "x"), Origin)).Throws<SelectionException>();
        var o = await s.Checkout.Reserve(s.View("o-free"), s.Items("o-free"), ("f@example.test", "無料 太郎"), Origin);
        await Assert.That(o.Status).IsEqualTo(Status.Paid);
        await Assert.That(o.Method).IsEqualTo("free");
        await Assert.That(o.Amount).IsEqualTo(0);
        await Assert.That(Join.Of(s.Outbox.Sent[0].Attachments!.Select(a => a.FileName))).IsEqualTo("free.txt");
    }

    [Test]
    public async Task メールが送れなくても予約は残る()
    {
        using var s = await Ready();
        s.Outbox.Fail = true;
        var o = await s.Checkout.Reserve(s.View("o-ticket"), s.Items("o-ticket"), ("r@example.test", "x"), Origin);
        var saved = s.F.Orders.ById(o.Id)!;
        await Assert.That(saved.Status).IsEqualTo(Status.Unpaid);
        await Assert.That(saved.MailedAt).IsNull();
    }

    [Test]
    public async Task 同じアドレスの予約は1時間に5件まで()
    {
        using var s = await Ready();
        Task<Order> Once() => s.Checkout.Reserve(s.View("o-ticket"), s.Items("o-ticket"), ("Flood@Example.test", "x"), Origin);
        for (var i = 0; i < 5; i++) await Once();
        await Assert.That(Once).Throws<SelectionException>().WithMessageContaining("予約が続いています");
    }

    [Test]
    public async Task ダウンロードは支払い済みの注文のその商品のファイルだけ_期限は支払った日から()
    {
        using var s = await Ready();
        var items = s.Items("o-dl");
        var paid = s.F.Orders.Create(new() { Channel = Channel.Online, Method = "card", Status = Status.Paid, Email = "d@example.test", Items = items });
        await Assert.That(s.Downloads.Resolve(paid.Token, "o-dl", "guide.pdf").Path).IsNotNull();
        await Assert.That(s.Downloads.Resolve(paid.Token, "o-dl", "nope.pdf")).IsEqualTo(((string?)null, 404));
        await Assert.That(s.Downloads.Resolve(paid.Token, "o-free", "free.txt")).IsEqualTo(((string?)null, 404));
        await Assert.That(s.Downloads.Resolve("nope", "o-dl", "guide.pdf")).IsEqualTo(((string?)null, 404));
        // ほかの商品のフォルダへ出ようとする名前
        await Assert.That(s.Downloads.Resolve(paid.Token, "o-dl", "../../o-free/files/free.txt")).IsEqualTo(((string?)null, 404));
        var pending = s.F.Orders.Create(new() { Channel = Channel.Online, Method = "konbini", Status = Status.Pending, Email = "d@example.test", Items = items });
        await Assert.That(s.Downloads.Resolve(pending.Token, "o-dl", "guide.pdf")).IsEqualTo(((string?)null, 404));
        using (var c = s.F.Db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE purchase SET paidAt = $t WHERE id = $id";
            cmd.Parameters.AddWithValue("$t", Clock.Now() - (31L * 86_400_000));
            cmd.Parameters.AddWithValue("$id", paid.Id);
            cmd.ExecuteNonQuery();
        }
        await Assert.That(s.Downloads.Resolve(paid.Token, "o-dl", "guide.pdf")).IsEqualTo(((string?)null, 410));
    }

    [Test]
    public async Task PUBLIC_URLがあればリンクのoriginはリクエストのHostではなくそれ()
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("evil.example");
        await Assert.That(Site.Origin(http.Request, null)).IsEqualTo("https://evil.example");
        await Assert.That(Site.Origin(http.Request, "https://shop.example.test/")).IsEqualTo("https://shop.example.test");
    }

    [Test]
    public async Task ダウンロードのファイル名はRFC5987の形()
    {
        await Assert.That(Endpoints.PublicEndpoints.ContentDisposition("見本 (1).zip"))
            .IsEqualTo("attachment; filename*=UTF-8''%E8%A6%8B%E6%9C%AC%20(1).zip");
    }
}

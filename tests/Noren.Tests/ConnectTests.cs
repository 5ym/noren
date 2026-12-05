using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Noren.Data;
using Noren.Domain;
using Noren.Endpoints;
using Noren.Services;

namespace Noren.Tests;

/// <summary>saas の Stripe Connect の決済 (docs/saas.md の「PR 13」)。連結アカウントの呼び出し・手数料・api. の thin のイベント</summary>
public class ConnectTests
{
    const string Base = "shop.test";
    const string Secret = "whsec_test_secret";

    /// <summary>連結アカウント (Stripe-Account) とパスごとに決まった JSON を返す偽の Stripe。送られた要求を全部残す</summary>
    internal sealed class Fake : HttpMessageHandler, IHttpClientFactory
    {
        readonly Dictionary<(string?, string), (HttpStatusCode, string)> answers = [];
        readonly Lock gate = new();

        public sealed record Sent(string Method, string? Account, string Path, string? Body, string? Idempotency = null, string? Version = null);

        public List<Sent> Requests { get; } = [];

        public Fake On(string? account, string path, object json, HttpStatusCode status = HttpStatusCode.OK)
        {
            lock (gate) answers[(account, path)] = (status, json as string ?? JsonSerializer.Serialize(json));
            return this;
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var account = request.Headers.TryGetValues("Stripe-Account", out var v) ? v.Single() : null;
            var path = request.RequestUri!.PathAndQuery;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            (HttpStatusCode Status, string Body) answer;
            lock (gate)
            {
                Requests.Add(new(request.Method.Method, account, path, body,
                    request.Headers.TryGetValues("Idempotency-Key", out var k) ? k.Single() : null,
                    request.Headers.TryGetValues("Stripe-Version", out var sv) ? sv.Single() : null));
                answer = answers.TryGetValue((account, path), out var a) ? a : (HttpStatusCode.NotFound, """{"error":{"message":"No such object"}}""");
            }
            return new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>店 a と b (どちらも連結アカウントつき) と、api. と店の入口を持つアプリ</summary>
    sealed class World : IAsyncDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "noren-tests", Guid.NewGuid().ToString("N"));
        public SaasConfig Config { get; }
        public Shops Shops { get; }
        public Fake Stripe { get; } = new();
        public Outbox Mail { get; } = new();
        public string A { get; }
        public string B { get; }
        public ShopContext ShopA => Shops.ForBackground(A, "test");
        public ShopContext ShopB => Shops.ForBackground(B, "test");
        WebApplication? app;
        public HttpClient Client { get; private set; } = default!;

        public World()
        {
            Directory.CreateDirectory(Dir);
            Config = new SaasConfig(Base, Path.Combine(Dir, "control.db"), Path.Combine(Dir, "shops")) { FeeBp = 1000 };
            Shops = Shops.Open(Config, NullLogger<Shops>.Instance);
            A = Shops.Create("a");
            B = Shops.Create("b");
            Shops.AddStripeAccount(A, "acct_a");
            Shops.AddStripeAccount(B, "acct_b");
            foreach (var shop in new[] { ShopA, ShopB })
            {
                var products = new Products(shop.Db, shop.ProductsDir);
                products.Create("shirt", "シャツ", "1234", Kind.Goods);
            }
        }

        public async Task Start()
        {
            var b = WebApplication.CreateSlimBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Host.UseDefaultServiceProvider(o => { o.ValidateScopes = true; o.ValidateOnBuild = true; });
            b.Services.AddNorenShop(Shops);
            b.Services.AddSingleton<IHttpClientFactory>(Stripe);
            b.Services.AddScoped<IMailSender>(_ => Mail);
            app = b.Build();
            app.UseApiHost(Config);
            app.UseShop();
            app.MapPublic();
            await app.StartAsync();
            Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.First()) };
        }

        /// <summary>決済前の注文と、それに付く Session (Stripe の偽物にも置く)</summary>
        public Order Open(ShopContext shop, string account, string sessionId, long? fee = 123, string? paymentIntent = "pi_1", long? stripeFee = 123)
        {
            var orders = new Orders(shop.Db);
            var p = new Products(shop.Db, shop.ProductsDir).Get("shirt")!;
            var order = orders.Create(new()
            {
                Channel = Channel.Online,
                Method = "stripe",
                Status = Status.Open,
                Items = [new Orders.NewItem(p.Slug, p.Name, p.Kind, null, null, p.Price, 1)],
                FeeAmount = fee,
            });
            orders.AttachSession(order.Id, sessionId);
            Stripe.On(account, $"/v1/checkout/sessions/{sessionId}", Session(sessionId, order.Amount, paymentIntent));
            if (paymentIntent is not null)
                Stripe.On(account, $"/v1/payment_intents/{paymentIntent}", new { id = paymentIntent, application_fee_amount = stripeFee });
            return order;
        }

        public static object Session(string id, long amount, string? paymentIntent, string status = "paid") => new
        {
            id,
            @object = "checkout.session",
            payment_status = status,
            amount_total = amount,
            currency = "jpy",
            payment_intent = paymentIntent,
            payment_method_types = new[] { "card" },
            customer_details = new { email = "buyer@example.test", name = "購入 太郎" },
            metadata = new { origin = "https://evil.example" },
        };

        public async Task<(HttpStatusCode Status, string Body)> Send(string type, string context, string objectId, bool livemode = false, string host = "api.shop.test", string path = "/stripe/webhook", string secret = Secret)
        {
            var payload = JsonSerializer.Serialize(new
            {
                id = $"evt_{Guid.NewGuid():N}",
                @object = "v2.core.event",
                type,
                livemode,
                created = "2026-12-05T00:00:00.000Z",
                context,
                related_object = new { id = objectId, type = "checkout_session", url = $"/v1/checkout/sessions/{objectId}" },
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            req.Headers.Host = host;
            req.Headers.Add("Stripe-Signature", StripeHeader.Sign(payload, secret));
            using var res = await Client.SendAsync(req);
            return (res.StatusCode, await res.Content.ReadAsStringAsync());
        }

        public Order Get(ShopContext shop, long id) => new Orders(shop.Db).ById(id)!;

        public async ValueTask DisposeAsync()
        {
            if (app is not null) await app.DisposeAsync();
            Client?.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Dir, recursive: true);
            }
            catch (IOException)
            {
                // 一時フォルダなので、消せなくても困らない
            }
        }
    }

    static async Task<World> Started()
    {
        var w = new World();
        await w.Start();
        return w;
    }

    // ---- 設定と呼び出しの型 ----

    [Test]
    public async Task 手数料の百分率は浮動小数を通さず万分率にする()
    {
        await Assert.That(SaasConfig.ParseFeePercent("12.34")).IsEqualTo(1234L);
        await Assert.That(SaasConfig.ParseFeePercent("12.5")).IsEqualTo(1250L);
        await Assert.That(SaasConfig.ParseFeePercent("0")).IsEqualTo(0L);
        await Assert.That(SaasConfig.ParseFeePercent("99.99")).IsEqualTo(9999L);
        foreach (var bad in new[] { null, "", "100", "-1", "1.234", "01", "1.", ".5", "1e2", " 1", "1,5" })
            await Assert.That(SaasConfig.ParseFeePercent(bad)).IsNull().Because(bad ?? "null");
    }

    [Test]
    public async Task saasでキーを入れるなら手数料が要る()
    {
        static Func<string, string?> Env(params (string Key, string Value)[] values) =>
            name => values.FirstOrDefault(v => v.Key == name).Value ?? SaasTests.MailEnv(name);

        (string, string) saas = ("NOREN_MODE", "saas"), domain = ("SAAS_BASE_DOMAIN", Base);
        await Assert.That(SaasConfig.From(Env(saas, domain))!.FeeBp).IsNull();
        await Assert.That(() => SaasConfig.From(Env(saas, domain, ("STRIPE_SECRET_KEY", "sk_test_x")))).Throws<InvalidOperationException>();
        await Assert.That(() => SaasConfig.From(Env(saas, domain, ("STRIPE_SECRET_KEY", "sk_test_x"), ("PLATFORM_FEE_PERCENT", "100")))).Throws<InvalidOperationException>();
        await Assert.That(() => SaasConfig.From(Env(saas, domain, ("STRIPE_SECRET_KEY", "sk_test_x"), ("PLATFORM_FEE_PERCENT", "1.234")))).Throws<InvalidOperationException>();
        var ok = SaasConfig.From(Env(saas, domain, ("STRIPE_SECRET_KEY", "sk_test_x"), ("STRIPE_WEBHOOK_SECRET", "whsec_x"), ("PLATFORM_FEE_PERCENT", "3.6")))!;
        await Assert.That(ok.FeeBp).IsEqualTo(360L);
    }

    [Test]
    public async Task saasの呼び出しは連結アカウントが無ければ例外で_あればStripe_Accountを付ける()
    {
        var fake = new Fake().On("acct_a", "/v1/checkout/sessions/cs_test_x", World.Session("cs_test_x", 1, null));
        var root = new StripeApi(fake, connected: true);
        await Assert.That(() => root.GetCheckoutSession("cs_test_x")).Throws<InvalidOperationException>();
        await Assert.That(() => root.For(null)).Throws<InvalidOperationException>();
        await Assert.That(() => root.For("")).Throws<InvalidOperationException>();
        await root.For("acct_a").GetCheckoutSession("cs_test_x");
        // single は今のまま付けない
        await Assert.That(fake.Requests.Count).IsEqualTo(1);
        await Assert.That(fake.Requests[0].Account).IsEqualTo("acct_a");
        var single = new Fake().On(null, "/v1/checkout/sessions/cs_test_x", World.Session("cs_test_x", 1, null));
        await new StripeApi(single).GetCheckoutSession("cs_test_x");
        await Assert.That(single.Requests[0].Account).IsNull();
    }

    [Test]
    public async Task 店の今のアカウントは一番新しい行で_古いアカウントからも店を引ける()
    {
        await using var w = new World();
        await Assert.That(w.Shops.StripeAccountOf(w.A)).IsEqualTo("acct_a");
        w.Shops.AddStripeAccount(w.A, "acct_a2");
        await Assert.That(w.Shops.StripeAccountOf(w.A)).IsEqualTo("acct_a2");
        await Assert.That(w.Shops.ShopOfStripeAccount("acct_a")).IsEqualTo(w.A);
        await Assert.That(w.Shops.ShopOfStripeAccount("acct_a2")).IsEqualTo(w.A);
        await Assert.That(w.Shops.ShopOfStripeAccount("acct_nobody")).IsNull();
        var c = w.Shops.Create("c");
        await Assert.That(w.Shops.StripeAccountOf(c)).IsNull();
    }

    // ---- Checkout ----

    static Checkout NewCheckout(World w, ShopContext shop, ShopStripe pay, bool tokushoho = true)
    {
        var mail = new Outbox();
        var settings = new Settings(shop.Db);
        var products = new Products(shop.Db, shop.ProductsDir);
        var notifier = new Notifier(new NoHttp(), NullLogger<Notifier>.Instance);
        if (tokushoho) TokushohoTests.Fill(settings);
        return new Checkout(new Orders(shop.Db), pay, settings, new Deliverer(settings, products, mail), notifier, NullLogger<Checkout>.Instance);
    }

    [Test]
    public async Task saasのCheckoutは連結アカウントで作り_手数料を切り捨てで送って注文に書き_originは送らない()
    {
        await using var w = new World();
        w.Stripe.On("acct_a", "/v1/checkout/sessions", new { id = "cs_test_new", url = "https://checkout.stripe.test/x" });
        var shop = w.ShopA;
        var pay = new ShopStripe(new StripeApi(w.Stripe, connected: true).For("acct_a"), saas: true, feeBp: 1000);
        var product = new Products(shop.Db, shop.ProductsDir).Get("shirt")!;
        var url = await NewCheckout(w, shop, pay).Start(product, [new Orders.NewItem("shirt", "シャツ", Kind.Goods, null, null, 1234, 1)], "https://a.shop.test");
        await Assert.That(url).IsEqualTo("https://checkout.stripe.test/x");
        var sent = w.Stripe.Requests.Single();
        await Assert.That(sent.Account).IsEqualTo("acct_a");
        var form = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(sent.Body);
        // 1234 × 10% = 123.4 → 123
        await Assert.That(form["payment_intent_data[application_fee_amount]"].ToString()).IsEqualTo("123");
        await Assert.That(form.ContainsKey("metadata[origin]")).IsFalse();
        // 最後のボタンのある Stripe の決済画面にも特商法の表記 (docs/saas.md の「PR 17b」)
        await Assert.That(form["custom_text[submit][message]"].ToString()).IsEqualTo("特定商取引法に基づく表記: https://a.shop.test/tokushoho");
        var order = new Orders(shop.Db).BySession("cs_test_new")!;
        await Assert.That(order.FeeAmount).IsEqualTo(123L);
    }

    [Test]
    public async Task 手数料が0なら送らずに0を書く()
    {
        await using var w = new World();
        w.Stripe.On("acct_a", "/v1/checkout/sessions", new { id = "cs_test_zero", url = "https://checkout.stripe.test/z" });
        var shop = w.ShopA;
        var pay = new ShopStripe(new StripeApi(w.Stripe, connected: true).For("acct_a"), saas: true, feeBp: 0);
        var product = new Products(shop.Db, shop.ProductsDir).Get("shirt")!;
        await NewCheckout(w, shop, pay).Start(product, [new Orders.NewItem("shirt", "シャツ", Kind.Goods, null, null, 1234, 1)], "https://a.shop.test");
        var form = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(w.Stripe.Requests.Single().Body);
        await Assert.That(form.ContainsKey("payment_intent_data[application_fee_amount]")).IsFalse();
        await Assert.That(new Orders(shop.Db).BySession("cs_test_zero")!.FeeAmount).IsEqualTo(0L);
    }

    [Test]
    public async Task 連結アカウントの無い店はボタンを出さずCheckoutも作らない()
    {
        await using var w = new World();
        var shop = w.ShopA;
        var pay = new ShopStripe(null, saas: true, feeBp: 1000);
        await Assert.That(pay.Available).IsFalse();
        var product = new Products(shop.Db, shop.ProductsDir).Get("shirt")!;
        await Assert.That(() => NewCheckout(w, shop, pay).Start(product, [new Orders.NewItem("shirt", "シャツ", Kind.Goods, null, null, 1234, 1)], "https://a.shop.test"))
            .Throws<SelectionException>();
        await Assert.That(w.Stripe.Requests).IsEmpty();
        await Assert.That(new Orders(shop.Db).List().Count).IsEqualTo(0);
    }

    [Test]
    public async Task 特商法の表記が欠けたsaasの店は購入も申し込みも断り何も作らない()
    {
        await using var w = new World();
        w.Stripe.On("acct_a", "/v1/checkout/sessions", new { id = "cs_test_ready", url = "https://checkout.stripe.test/r" });
        var shop = w.ShopA;
        var pay = new ShopStripe(new StripeApi(w.Stripe, connected: true).For("acct_a"), saas: true, feeBp: 1000);
        var products = new Products(shop.Db, shop.ProductsDir);
        products.Create("free", "無料の品", "0", Kind.Goods);
        var item = new Orders.NewItem("shirt", "シャツ", Kind.Goods, null, null, 1234, 1);
        var unready = NewCheckout(w, shop, pay, tokushoho: false);
        await Assert.That(() => unready.Start(products.Get("shirt")!, [item], "https://a.shop.test")).Throws<SelectionException>();
        await Assert.That(() => unready.Reserve(products.Get("free")!, [new Orders.NewItem("free", "無料の品", Kind.Goods, null, null, 0, 1)], ("x@example.test", "X"), "https://a.shop.test"))
            .Throws<SelectionException>();
        await Assert.That(w.Stripe.Requests).IsEmpty();
        await Assert.That(new Orders(shop.Db).List().Count).IsEqualTo(0);
        // 埋めると買える
        await NewCheckout(w, shop, pay).Start(products.Get("shirt")!, [item], "https://a.shop.test");
        await Assert.That(w.Stripe.Requests.Count).IsEqualTo(1);
    }

    // ---- api. の thin のイベント ----

    [Test]
    public async Task 払い済みのイベントでcontextの店の注文だけが進み_取り直したSessionで決まる()
    {
        await using var w = await Started();
        // 同じ Session ID の注文を 2 つの店に作る (起きないが、店は context だけで決まることを見る)
        var a = w.Open(w.ShopA, "acct_a", "cs_test_same");
        var b = w.Open(w.ShopB, "acct_b", "cs_test_same");
        await Assert.That(await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_same")).IsEqualTo((HttpStatusCode.OK, "delivered"));
        await Assert.That(w.Get(w.ShopA, a.Id).Status).IsEqualTo(Status.Paid);
        await Assert.That(w.Get(w.ShopA, a.Id).PaymentIntentId).IsEqualTo("pi_1");
        await Assert.That(w.Get(w.ShopB, b.Id).Status).IsEqualTo(Status.Open);
        // Stripe への呼び出しはみな context のアカウント
        await Assert.That(w.Stripe.Requests.All(r => r.Account == "acct_a")).IsTrue();
        // 納品のリンクは店の正式な origin (Session の metadata[origin] は店が書き換えられるので読まない)
        var mail = w.Mail.Sent.Single(m => m.To == "buyer@example.test");
        await Assert.That(mail.Text).Contains($"https://a.shop.test/orders/{a.Token}");
        await Assert.That(mail.Text).DoesNotContain("evil.example");
    }

    [Test]
    public async Task 知らないcontext_livemode違い_知らないtypeは200で何もしない()
    {
        await using var w = await Started();
        var a = w.Open(w.ShopA, "acct_a", "cs_test_a");
        await Assert.That((await w.Send("v1.checkout.session.completed", "acct_nobody", "cs_test_a")).Body).IsEqualTo("unknown account");
        await Assert.That((await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_a", livemode: true)).Body).IsEqualTo("livemode mismatch");
        await Assert.That((await w.Send("v1.customer.created", "acct_a", "cs_test_a")).Body).IsEqualTo("ignored");
        // v1. の無い (スナップショットの) 名前は thin の送り先では扱わない
        await Assert.That((await w.Send("checkout.session.completed", "acct_a", "cs_test_a")).Body).IsEqualTo("ignored");
        await Assert.That(w.Get(w.ShopA, a.Id).Status).IsEqualTo(Status.Open);
        await Assert.That(w.Stripe.Requests).IsEmpty();
    }

    [Test]
    public async Task 署名違いは400で_ほかの口とGETは404で_店のHostのWebhookは404で何もしない()
    {
        await using var w = await Started();
        var a = w.Open(w.ShopA, "acct_a", "cs_test_a");
        await Assert.That((await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_a", secret: "whsec_other")).Status).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_a", path: "/api/stripe/webhook")).Status).IsEqualTo(HttpStatusCode.NotFound);
        using (var get = new HttpRequestMessage(HttpMethod.Get, "/stripe/webhook"))
        {
            get.Headers.Host = "api.shop.test";
            await Assert.That((await w.Client.SendAsync(get)).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        using (var health = new HttpRequestMessage(HttpMethod.Get, "/api/health"))
        {
            health.Headers.Host = "api.shop.test";
            await Assert.That((await w.Client.SendAsync(health)).StatusCode).IsEqualTo(HttpStatusCode.OK);
        }
        await Assert.That((await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_a", host: "a.shop.test", path: "/api/stripe/webhook")).Status).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(w.Get(w.ShopA, a.Id).Status).IsEqualTo(Status.Open);
    }

    [Test]
    public async Task Sessionを取り直せなければ500で_再送で進む()
    {
        await using var w = await Started();
        var a = w.Open(w.ShopA, "acct_a", "cs_test_a");
        w.Stripe.On("acct_a", "/v1/checkout/sessions/cs_test_a", """{"error":{"message":"down"}}""", HttpStatusCode.BadGateway);
        await Assert.That(await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_a")).IsEqualTo((HttpStatusCode.InternalServerError, "lookup failed"));
        w.Stripe.On("acct_a", "/v1/checkout/sessions/cs_test_a", World.Session("cs_test_a", a.Amount, "pi_1"));
        await Assert.That((await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_a")).Body).IsEqualTo("delivered");
    }

    [Test]
    public async Task PaymentIntentを取れなければ500で_再送で納品する()
    {
        await using var w = await Started();
        var a = w.Open(w.ShopA, "acct_a", "cs_test_a");
        w.Stripe.On("acct_a", "/v1/payment_intents/pi_1", """{"error":{"message":"down"}}""", HttpStatusCode.ServiceUnavailable);
        await Assert.That(await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_a")).IsEqualTo((HttpStatusCode.InternalServerError, "lookup failed"));
        await Assert.That(w.Get(w.ShopA, a.Id).Status).IsEqualTo(Status.Open);
        w.Stripe.On("acct_a", "/v1/payment_intents/pi_1", new { id = "pi_1", application_fee_amount = 123 });
        await Assert.That((await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_a")).Body).IsEqualTo("delivered");
    }

    [Test]
    public async Task 手数料が注文と違えば納品しない_0円の手数料で無いのは通る()
    {
        await using var w = await Started();
        var bad = w.Open(w.ShopA, "acct_a", "cs_test_bad", fee: 123, paymentIntent: "pi_bad", stripeFee: 1);
        await Assert.That(await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_bad")).IsEqualTo((HttpStatusCode.OK, "fee mismatch"));
        await Assert.That(w.Get(w.ShopA, bad.Id).Status).IsEqualTo(Status.Open);
        var missing = w.Open(w.ShopA, "acct_a", "cs_test_missing", fee: 123, paymentIntent: "pi_missing", stripeFee: null);
        await Assert.That((await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_missing")).Body).IsEqualTo("fee mismatch");
        await Assert.That(w.Get(w.ShopA, missing.Id).Status).IsEqualTo(Status.Open);
        var zero = w.Open(w.ShopA, "acct_a", "cs_test_zero", fee: 0, paymentIntent: "pi_zero", stripeFee: null);
        await Assert.That((await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_zero")).Body).IsEqualTo("delivered");
        await Assert.That(w.Get(w.ShopA, zero.Id).Status).IsEqualTo(Status.Paid);
    }

    [Test]
    public async Task 店が自分で作ったCheckoutは200で捨てる()
    {
        await using var w = await Started();
        w.Stripe.On("acct_a", "/v1/checkout/sessions/cs_test_own", World.Session("cs_test_own", 1, "pi_own"));
        await Assert.That(await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_own")).IsEqualTo((HttpStatusCode.OK, "unknown session"));
    }

    [Test]
    public async Task 古いアカウントのイベントでも店を引ける()
    {
        await using var w = await Started();
        var a = w.Open(w.ShopA, "acct_a", "cs_test_old");
        w.Shops.AddStripeAccount(w.A, "acct_a2");
        await Assert.That((await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_old")).Body).IsEqualTo("delivered");
        await Assert.That(w.Get(w.ShopA, a.Id).Status).IsEqualTo(Status.Paid);
    }

    [Test]
    public async Task 全額の返金で止まり_refund_updatedはrefundからchargeを引いて評価し直す()
    {
        await using var w = await Started();
        var a = w.Open(w.ShopA, "acct_a", "cs_test_r");
        await Assert.That((await w.Send("v1.checkout.session.completed", "acct_a", "cs_test_r")).Body).IsEqualTo("delivered");
        w.Stripe.On("acct_a", "/v1/charges/ch_1", new { id = "ch_1", @object = "charge", payment_intent = "pi_1", amount = a.Amount, amount_refunded = a.Amount, refunded = true });
        await Assert.That((await w.Send("v1.charge.refunded", "acct_a", "ch_1")).Body).IsEqualTo(Status.Refunded);
        await Assert.That(w.Get(w.ShopA, a.Id).Status).IsEqualTo(Status.Refunded);
        // 返金が取り消された: refund から charge を引き、Session を取り直して評価し直す
        w.Stripe.On("acct_a", "/v1/refunds/re_1", new { id = "re_1", @object = "refund", charge = "ch_1", status = "canceled" });
        w.Stripe.On("acct_a", "/v1/charges/ch_1", new { id = "ch_1", @object = "charge", payment_intent = "pi_1", amount = a.Amount, amount_refunded = 0, refunded = false });
        w.Stripe.On("acct_a", "/v1/checkout/sessions?payment_intent=pi_1&limit=1", new { data = new[] { World.Session("cs_test_r", a.Amount, "pi_1") } });
        var (status, body) = await w.Send("v1.refund.updated", "acct_a", "re_1");
        await Assert.That(status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(body).StartsWith("unrefunded");
        await Assert.That(w.Get(w.ShopA, a.Id).Status).IsEqualTo(Status.Paid);
        await Assert.That(w.Stripe.Requests.All(r => r.Account == "acct_a")).IsTrue();
        // charge の無い refund は捨てる
        w.Stripe.On("acct_a", "/v1/refunds/re_2", new { id = "re_2", @object = "refund" });
        await Assert.That(await w.Send("v1.refund.updated", "acct_a", "re_2")).IsEqualTo((HttpStatusCode.OK, "ignored"));
    }

    // ---- 全額の返金で手数料を返す (docs/saas.md の「PR 15」) ----

    /// <summary>払って納品した注文と、その charge (application_fee つき)</summary>
    static async Task<Order> Paid(World w, string session, long refunded, string? fee = "fee_1", long feeAmount = 123, string refundStatus = "succeeded")
    {
        var a = w.Open(w.ShopA, "acct_a", session, fee: feeAmount, stripeFee: feeAmount);
        w.Stripe.On("acct_a", "/v1/refunds?charge=ch_1&limit=100", new { data = new[] { new { id = "re_1", @object = "refund", charge = "ch_1", status = refundStatus } } });
        await w.Send("v1.checkout.session.completed", "acct_a", session);
        w.Stripe.On("acct_a", "/v1/charges/ch_1", new { id = "ch_1", @object = "charge", payment_intent = "pi_1", amount = a.Amount, amount_refunded = refunded, refunded = refunded >= a.Amount, application_fee = fee });
        return a;
    }

    static object Fee(string account = "acct_a", bool refunded = false) =>
        new { id = "fee_1", @object = "application_fee", account, amount = 123, amount_refunded = refunded ? 123 : 0, refunded };

    [Test]
    public async Task 全額の返金で手数料をプラットフォームとして鍵つきで返し_返したあとは呼ばない()
    {
        await using var w = await Started();
        var a = await Paid(w, "cs_test_f", 1234);
        w.Stripe.On(null, "/v1/application_fees/fee_1", Fee());
        w.Stripe.On(null, "/v1/application_fees/fee_1/refunds", new { id = "fr_1", @object = "fee_refund" });

        await Assert.That((await w.Send("v1.charge.refunded", "acct_a", "ch_1")).Body).IsEqualTo(Status.Refunded);
        var refund = w.Stripe.Requests.Single(r => r.Path == "/v1/application_fees/fee_1/refunds");
        await Assert.That(refund.Method).IsEqualTo("POST");
        await Assert.That(refund.Account).IsNull();
        await Assert.That(refund.Idempotency).IsEqualTo("noren-fee-refund-fee_1");
        // 額を付けない (残りを全部)
        await Assert.That(refund.Body).IsEqualTo("");
        await Assert.That(w.Stripe.Requests.Single(r => r.Path == "/v1/application_fees/fee_1").Account).IsNull();

        // 二度目のイベント: Stripe が返したと言うので、もう返さない
        w.Stripe.On(null, "/v1/application_fees/fee_1", Fee(refunded: true));
        await Assert.That((await w.Send("v1.charge.refunded", "acct_a", "ch_1")).Body).IsEqualTo("already refunded");
        await Assert.That(w.Stripe.Requests.Count(r => r.Path == "/v1/application_fees/fee_1/refunds")).IsEqualTo(1);
        await Assert.That(w.Get(w.ShopA, a.Id).Status).IsEqualTo(Status.Refunded);
    }

    [Test]
    public async Task 一部の返金_手数料0の注文_手数料の無いchargeでは手数料を返さない()
    {
        await using var w = await Started();
        await Paid(w, "cs_test_p", 100);
        await Assert.That((await w.Send("v1.charge.refunded", "acct_a", "ch_1")).Body).IsEqualTo("not fully refunded");
        await using var w2 = await Started();
        await Paid(w2, "cs_test_z", 1234, feeAmount: 0);
        await Assert.That((await w2.Send("v1.charge.refunded", "acct_a", "ch_1")).Body).IsEqualTo(Status.Refunded);
        await using var w3 = await Started();
        await Paid(w3, "cs_test_n", 1234, fee: null);
        await Assert.That((await w3.Send("v1.charge.refunded", "acct_a", "ch_1")).Body).IsEqualTo(Status.Refunded);
        await Assert.That(w.Stripe.Requests.Concat(w2.Stripe.Requests).Concat(w3.Stripe.Requests)
            .Any(r => r.Path.StartsWith("/v1/application_fees", StringComparison.Ordinal) || r.Path.StartsWith("/v1/refunds?", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task 返金が決まるまでは手数料を返さず200で_succeededのrefund_updatedで返す()
    {
        await using var w = await Started();
        await Paid(w, "cs_test_k", 1234, refundStatus: "requires_action");
        w.Stripe.On(null, "/v1/application_fees/fee_1", Fee());
        w.Stripe.On(null, "/v1/application_fees/fee_1/refunds", new { id = "fr_1" });
        await Assert.That((await w.Send("v1.charge.refunded", "acct_a", "ch_1")).Body).IsEqualTo(Status.Refunded);
        await Assert.That(w.Stripe.Requests.Any(r => r.Path.StartsWith("/v1/application_fees", StringComparison.Ordinal))).IsFalse();
        await Assert.That(w.Stripe.Requests.Single(r => r.Path.StartsWith("/v1/refunds?", StringComparison.Ordinal)).Account).IsEqualTo("acct_a");
        // 返金が決まった
        w.Stripe.On("acct_a", "/v1/refunds/re_1", new { id = "re_1", @object = "refund", charge = "ch_1", status = "succeeded" });
        w.Stripe.On("acct_a", "/v1/refunds?charge=ch_1&limit=100", new { data = new[] { new { id = "re_1", status = "succeeded" } } });
        await Assert.That((await w.Send("v1.refund.updated", "acct_a", "re_1")).Body).IsEqualTo("already refunded");
        await Assert.That(w.Stripe.Requests.Count(r => r.Path == "/v1/application_fees/fee_1/refunds")).IsEqualTo(1);
    }

    [Test]
    public async Task 手数料がこのプラットフォームに無ければ返さず200()
    {
        await using var w = await Started();
        await Paid(w, "cs_test_x", 1234);
        // 偽の Stripe は知らない手数料に 404
        await Assert.That(await w.Send("v1.charge.refunded", "acct_a", "ch_1")).IsEqualTo((HttpStatusCode.OK, Status.Refunded));
        await Assert.That(w.Stripe.Requests.Any(r => r.Path == "/v1/application_fees/fee_1/refunds")).IsFalse();
    }

    [Test]
    public async Task 別のアカウントの手数料は返さない()
    {
        await using var w = await Started();
        await Paid(w, "cs_test_o", 1234);
        w.Stripe.On(null, "/v1/application_fees/fee_1", Fee(account: "acct_b"));
        await Assert.That((await w.Send("v1.charge.refunded", "acct_a", "ch_1")).Body).IsEqualTo(Status.Refunded);
        await Assert.That(w.Stripe.Requests.Any(r => r.Path == "/v1/application_fees/fee_1/refunds")).IsFalse();
    }

    [Test]
    public async Task 手数料を取れない_返せないときは500で_注文は返金済みのまま再送で返す()
    {
        await using var w = await Started();
        var a = await Paid(w, "cs_test_e", 1234);
        // 取れない
        w.Stripe.On(null, "/v1/application_fees/fee_1", new { error = new { message = "down" } }, HttpStatusCode.ServiceUnavailable);
        await Assert.That((await w.Send("v1.charge.refunded", "acct_a", "ch_1")).Status).IsEqualTo(HttpStatusCode.InternalServerError);
        await Assert.That(w.Get(w.ShopA, a.Id).Status).IsEqualTo(Status.Refunded);
        // 返せない
        w.Stripe.On(null, "/v1/application_fees/fee_1", Fee());
        w.Stripe.On(null, "/v1/application_fees/fee_1/refunds", new { error = new { message = "down" } }, HttpStatusCode.ServiceUnavailable);
        await Assert.That((await w.Send("v1.charge.refunded", "acct_a", "ch_1")).Status).IsEqualTo(HttpStatusCode.InternalServerError);
        // 再送で返す
        w.Stripe.On(null, "/v1/application_fees/fee_1/refunds", new { id = "fr_1" });
        await Assert.That(await w.Send("v1.charge.refunded", "acct_a", "ch_1")).IsEqualTo((HttpStatusCode.OK, "already refunded"));
        await Assert.That(w.Stripe.Requests.Count(r => r.Path == "/v1/application_fees/fee_1/refunds")).IsEqualTo(2);
    }

    [Test]
    public async Task 返金が取り消されても返した手数料には触れない()
    {
        await using var w = await Started();
        var a = await Paid(w, "cs_test_c", 1234);
        w.Stripe.On(null, "/v1/application_fees/fee_1", Fee());
        w.Stripe.On(null, "/v1/application_fees/fee_1/refunds", new { id = "fr_1" });
        await w.Send("v1.charge.refunded", "acct_a", "ch_1");
        var before = w.Stripe.Requests.Count(r => r.Path.StartsWith("/v1/application_fees", StringComparison.Ordinal));
        w.Stripe.On("acct_a", "/v1/refunds/re_1", new { id = "re_1", @object = "refund", charge = "ch_1", status = "canceled" });
        w.Stripe.On("acct_a", "/v1/charges/ch_1", new { id = "ch_1", @object = "charge", payment_intent = "pi_1", amount = a.Amount, amount_refunded = 0, refunded = false, application_fee = "fee_1" });
        w.Stripe.On("acct_a", "/v1/checkout/sessions?payment_intent=pi_1&limit=1", new { data = new[] { World.Session("cs_test_c", a.Amount, "pi_1") } });
        await Assert.That((await w.Send("v1.refund.updated", "acct_a", "re_1")).Body).StartsWith("unrefunded");
        await Assert.That(w.Stripe.Requests.Count(r => r.Path.StartsWith("/v1/application_fees", StringComparison.Ordinal))).IsEqualTo(before);
    }

    [Test]
    public async Task 返金の一覧に続きがあれば決まっていないとみなして返さない()
    {
        await using var w = await Started();
        await Paid(w, "cs_test_m", 1234);
        w.Stripe.On("acct_a", "/v1/refunds?charge=ch_1&limit=100", new { data = new[] { new { id = "re_1", status = "succeeded" } }, has_more = true });
        w.Stripe.On(null, "/v1/application_fees/fee_1", Fee());
        await Assert.That((await w.Send("v1.charge.refunded", "acct_a", "ch_1")).Body).IsEqualTo(Status.Refunded);
        await Assert.That(w.Stripe.Requests.Any(r => r.Path.StartsWith("/v1/application_fees", StringComparison.Ordinal))).IsFalse();
    }
}

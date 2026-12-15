using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Noren.Data;
using Noren.Domain;
using Noren.Services;

namespace Noren.Tests;

/// <summary>saas の連結アカウントを作る・替える・登録を続ける、と「決済できるか」を写さないこと (docs/saas.md の「PR 14」)</summary>
[TestClass]
public class OnboardingTests
{
    const string Origin = "https://a.shop.test";

    static (long User, string Token) Member(AdminLoginTests.Platform p, string shop, string role, string subject)
    {
        var user = p.Admins.SignedIn(AdminLogin.Google, subject, subject);
        p.Admins.AddMember(shop, user, role);
        return (user, p.Admins.CreateSession(shop, user)!);
    }

    static (ConnectOnboarding Connect, ConnectTests.Fake Stripe) New(AdminLoginTests.Platform p)
    {
        var fake = new ConnectTests.Fake()
            .On(null, "/v2/core/account_links", new { @object = "v2.core.account_link", url = "https://connect.stripe.test/setup/x" });
        return (new ConnectOnboarding(p.Shops, new StripePlatform(fake), NullLogger<ConnectOnboarding>.Instance), fake);
    }

    [TestMethod]
    public async Task 作ると決まった鍵と本文でプラットフォームとして呼び_行と記録を書いて登録のリンクを返す()
    {
        using var p = new AdminLoginTests.Platform();
        var (connect, stripe) = New(p);
        stripe.On(null, "/v2/core/accounts", new { id = "acct_new", @object = "v2.core.account" });
        var (_, owner) = Member(p, p.A, "owner", "owner-1");

        var (outcome, url) = await connect.Create(owner, p.A, ConnectOnboarding.None, Origin);

        Assert.AreEqual(Admins.Outcome.Done, outcome);
        Assert.AreEqual("https://connect.stripe.test/setup/x", url);
        Assert.AreEqual("acct_new", p.Shops.StripeAccountOf(p.A));
        var create = stripe.Requests[0];
        Assert.AreEqual("/v2/core/accounts", create.Path);
        Assert.IsNull(create.Account);
        Assert.AreEqual($"noren-account-v1-{p.A}-none", create.Idempotency);
        Assert.AreEqual(StripePlatform.ApiVersion, create.Version);
        using (var body = JsonDocument.Parse(create.Body!))
        {
            var r = body.RootElement;
            Assert.AreEqual("full", r.GetProperty("dashboard").GetString());
            Assert.AreEqual("jp", r.GetProperty("identity").GetProperty("country").GetString());
            Assert.IsTrue(r.GetProperty("configuration").GetProperty("merchant").GetProperty("capabilities").GetProperty("card_payments").GetProperty("requested").GetBoolean());
            var resp = r.GetProperty("defaults").GetProperty("responsibilities");
            Assert.AreEqual("stripe", resp.GetProperty("fees_collector").GetString());
            Assert.AreEqual("stripe", resp.GetProperty("losses_collector").GetString());
            Assert.AreEqual(p.A, r.GetProperty("metadata").GetProperty("shop").GetString());
        }
        var link = stripe.Requests[1];
        Assert.AreEqual("/v2/core/account_links", link.Path);
        Assert.IsNull(link.Account);
        using (var body = JsonDocument.Parse(link.Body!))
        {
            var r = body.RootElement;
            Assert.AreEqual("acct_new", r.GetProperty("account").GetString());
            var use = r.GetProperty("use_case");
            Assert.AreEqual("account_onboarding", use.GetProperty("type").GetString());
            Assert.AreEqual(Origin + "/admin/payments", use.GetProperty("account_onboarding").GetProperty("return_url").GetString());
            Assert.AreEqual(Origin + "/admin/payments", use.GetProperty("account_onboarding").GetProperty("refresh_url").GetString());
            Assert.AreEqual("merchant", use.GetProperty("account_onboarding").GetProperty("configurations")[0].GetString());
        }
        Assert.AreEqual(1, p.Scalar($"SELECT COUNT(*) FROM audit WHERE shopId = '{p.A}' AND action = 'stripe.account'"));
        Assert.AreEqual(1, p.Scalar($"SELECT COUNT(*) FROM audit WHERE shopId = '{p.A}' AND action = 'stripe.link'"));
    }

    [TestMethod]
    public async Task 送り直しと古い画面からは作らず_同じ画面から2人が押しても行は1つ()
    {
        using var p = new AdminLoginTests.Platform();
        var (connect, stripe) = New(p);
        stripe.On(null, "/v2/core/accounts", new { id = "acct_same" });
        var (_, one) = Member(p, p.A, "owner", "owner-1");
        var (_, two) = Member(p, p.A, "owner", "owner-2");

        // 同じ画面 (replaces=none) の 2 人: Stripe は同じ鍵に同じアカウントを返す。2 人目が行を書く前に 1 人目が書いた形
        Assert.AreEqual(Admins.Outcome.Done, p.Admins.AddStripeAccount(one, p.A, "acct_same", null));
        Assert.AreEqual(Admins.Outcome.Done, p.Admins.AddStripeAccount(two, p.A, "acct_same", null));
        Assert.AreEqual(1, p.Scalar($"SELECT COUNT(*) FROM stripe_account WHERE shopId = '{p.A}'"));
        Assert.AreEqual(1, p.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'stripe.account'"));

        // 作ったあとに none のフォームを送り直しても、Stripe を呼ばない
        var (outcome, url) = await connect.Create(two, p.A, ConnectOnboarding.None, Origin);
        Assert.AreEqual(Admins.Outcome.Invalid, outcome);
        Assert.IsNull(url);
        // 知らないアカウント・空も同じ
        Assert.AreEqual(Admins.Outcome.Invalid, (await connect.Create(two, p.A, "acct_other", Origin)).Outcome);
        Assert.AreEqual(Admins.Outcome.Invalid, (await connect.Create(two, p.A, null, Origin)).Outcome);
        Assert.IsEmpty(stripe.Requests);
    }

    [TestMethod]
    public async Task 替えると今のアカウントの鍵で新しいアカウントを作り_新しい行が今のアカウントで古い行からも店を引ける()
    {
        using var p = new AdminLoginTests.Platform();
        var (connect, stripe) = New(p);
        var (_, owner) = Member(p, p.A, "owner", "owner-1");
        p.Admins.AddStripeAccount(owner, p.A, "acct_old", null);
        stripe.On(null, "/v2/core/accounts", new { id = "acct_next" });

        var (outcome, _) = await connect.Create(owner, p.A, "acct_old", Origin);

        Assert.AreEqual(Admins.Outcome.Done, outcome);
        Assert.AreEqual($"noren-account-v1-{p.A}-acct_old", stripe.Requests[0].Idempotency);
        Assert.AreEqual("acct_next", p.Shops.StripeAccountOf(p.A));
        Assert.AreEqual(p.A, p.Shops.ShopOfStripeAccount("acct_old"));
    }

    [TestMethod]
    public void 呼んでいる間に別の人が替えたら_古い画面のアカウントは今のアカウントにしない()
    {
        using var p = new AdminLoginTests.Platform();
        var (_, owner) = Member(p, p.A, "owner", "owner-1");
        p.Admins.AddStripeAccount(owner, p.A, "acct_old", null);
        // none の画面から作ったアカウントが、別の人が acct_old を入れたあとに返った
        Assert.AreEqual(Admins.Outcome.Invalid, p.Admins.AddStripeAccount(owner, p.A, "acct_late", null));
        Assert.AreEqual("acct_old", p.Shops.StripeAccountOf(p.A));
        Assert.AreEqual(1, p.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'stripe.account'"));
    }

    [TestMethod]
    public async Task ownerでない_控えが切れた_別の店の人はStripeを呼ばず何も書かない()
    {
        using var p = new AdminLoginTests.Platform();
        var (connect, stripe) = New(p);
        stripe.On(null, "/v2/core/accounts", new { id = "acct_x" });
        var (_, admin) = Member(p, p.A, "admin", "admin-1");
        var (_, other) = Member(p, p.B, "owner", "owner-b");
        var (_, expired) = Member(p, p.A, "owner", "owner-old");
        p.Exec($"UPDATE session SET createdAt = createdAt - {(long)TimeSpan.FromHours(13).TotalMilliseconds} WHERE tokenHash = '{Sessions.Hash(expired)}'");

        foreach (var token in new[] { admin, other, expired, null })
        {
            Assert.AreEqual(Admins.Outcome.Forbidden, (await connect.Create(token, p.A, ConnectOnboarding.None, Origin)).Outcome);
            Assert.AreEqual(Admins.Outcome.Forbidden, (await connect.Link(token, p.A, Origin)).Outcome);
        }
        Assert.IsEmpty(stripe.Requests);
        // Stripe を呼んだあとに降ろされた人 (行を書くトランザクションで owner を確かめ直す)
        Assert.AreEqual(Admins.Outcome.Forbidden, p.Admins.AddStripeAccount(admin, p.A, "acct_x", null));
        Assert.AreEqual(Admins.Outcome.Forbidden, p.Admins.AuditStripeLink(admin, p.A, "acct_x"));
        Assert.AreEqual(0, p.Scalar("SELECT COUNT(*) FROM stripe_account"));
        Assert.AreEqual(0, p.Scalar("SELECT COUNT(*) FROM audit"));
    }

    [TestMethod]
    public void 別の店のアカウントのidは足せない()
    {
        using var p = new AdminLoginTests.Platform();
        var (_, a) = Member(p, p.A, "owner", "owner-a");
        var (_, b) = Member(p, p.B, "owner", "owner-b");
        Assert.AreEqual(Admins.Outcome.Done, p.Admins.AddStripeAccount(b, p.B, "acct_b", null));
        Assert.AreEqual(Admins.Outcome.Forbidden, p.Admins.AddStripeAccount(a, p.A, "acct_b", null));
        Assert.IsNull(p.Shops.StripeAccountOf(p.A));
        Assert.AreEqual(p.B, p.Shops.ShopOfStripeAccount("acct_b"));
    }

    [TestMethod]
    public async Task 登録を続けるは今のアカウントのリンクを返して記録し_アカウントが無ければ呼ばない()
    {
        using var p = new AdminLoginTests.Platform();
        var (connect, stripe) = New(p);
        var (_, owner) = Member(p, p.A, "owner", "owner-1");
        Assert.AreEqual(Admins.Outcome.Invalid, (await connect.Link(owner, p.A, Origin)).Outcome);
        Assert.IsEmpty(stripe.Requests);

        p.Admins.AddStripeAccount(owner, p.A, "acct_old", null);
        p.Admins.AddStripeAccount(owner, p.A, "acct_now", "acct_old");
        var (outcome, url) = await connect.Link(owner, p.A, Origin);
        Assert.AreEqual(Admins.Outcome.Done, outcome);
        Assert.AreEqual("https://connect.stripe.test/setup/x", url);
        using var body = JsonDocument.Parse(stripe.Requests.Single().Body!);
        Assert.AreEqual("acct_now", body.RootElement.GetProperty("account").GetString());
        Assert.AreEqual(1, p.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'stripe.link'"));
    }

    [TestMethod]
    public async Task 決済できるかはincludeを付けて聞き_activeだけが真で_取れなければnull()
    {
        using var p = new AdminLoginTests.Platform();
        var (connect, stripe) = New(p);
        const string Q = "?include[0]=configuration.merchant";
        stripe.On(null, "/v2/core/accounts/acct_on" + Q, new { id = "acct_on", configuration = new { merchant = new { capabilities = new { card_payments = new { status = "active" } } } } });
        stripe.On(null, "/v2/core/accounts/acct_wait" + Q, new { id = "acct_wait", configuration = new { merchant = new { capabilities = new { card_payments = new { status = "restricted" } } } } });
        stripe.On(null, "/v2/core/accounts/acct_bare" + Q, new { id = "acct_bare", configuration = (object?)null });
        stripe.On(null, "/v2/core/accounts/acct_down" + Q, new { error = new { message = "boom" } }, HttpStatusCode.InternalServerError);

        Assert.IsTrue(await connect.AcceptsPayments("acct_on"));
        Assert.IsFalse(await connect.AcceptsPayments("acct_wait"));
        Assert.IsFalse(await connect.AcceptsPayments("acct_bare"));
        Assert.IsNull(await connect.AcceptsPayments("acct_down"));
        Assert.IsTrue(stripe.Requests.All(r => r.Account is null));
    }

    // ---- 購入 ----

    static async Task<(Func<Task<string>> Start, Orders Orders)> Buy(ConnectTests.Fake stripe, AdminLoginTests.Platform p, bool saas)
    {
        var shop = p.Shops.ForBackground(p.A, "test");
        var products = new Products(shop.Db, shop.ProductsDir);
        products.Create("shirt", "シャツ", "1234", Kind.Goods);
        var root = new StripeApi(stripe, connected: saas);
        var pay = new ShopStripe(saas ? root.For("acct_a") : root, saas, feeBp: 1000);
        var orders = new Orders(shop.Db);
        var settings = new Settings(shop.Db);
        TokushohoTests.Fill(settings);
        var checkout = new Noren.Services.Checkout(orders, pay, settings, new Deliverer(settings, products, new Outbox()),
            new Notifier(new NoHttp(), NullLogger<Notifier>.Instance), NullLogger<Noren.Services.Checkout>.Instance);
        var product = products.Get("shirt")!;
        await Task.CompletedTask;
        return (() => checkout.Start(product, [new Orders.NewItem("shirt", "シャツ", Kind.Goods, null, null, 1234, 1)], Origin), orders);
    }

    [TestMethod]
    public async Task saasでStripeが400で断れば注文を消して決済を受け付けていないと出す()
    {
        using var p = new AdminLoginTests.Platform();
        var stripe = new ConnectTests.Fake().On("acct_a", "/v1/checkout/sessions",
            new { error = new { type = "invalid_request_error", message = "Your account cannot currently make charges." } }, HttpStatusCode.BadRequest);
        var (start, orders) = await Buy(stripe, p, saas: true);
        var e = await Assert.ThrowsAsync<SelectionException>(async () => { await start(); });
        Assert.AreEqual("この店は今、決済を受け付けていません", e!.Message);
        Assert.AreEqual(0, orders.List().Count);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.InternalServerError, true)]
    [DataRow(HttpStatusCode.Unauthorized, true)]
    [DataRow(HttpStatusCode.BadRequest, false)]
    public async Task ほかの断りとsingleの400は今のまま(HttpStatusCode status, bool saas)
    {
        using var p = new AdminLoginTests.Platform();
        var stripe = new ConnectTests.Fake().On(saas ? "acct_a" : null, "/v1/checkout/sessions", new { error = new { message = "no" } }, status);
        var (start, orders) = await Buy(stripe, p, saas);
        await Assert.ThrowsAsync<StripeException>(async () => { await start(); });
        Assert.AreEqual(0, orders.List().Count);
    }
}

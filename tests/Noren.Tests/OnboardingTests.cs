using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Noren.Data;
using Noren.Domain;
using Noren.Services;

namespace Noren.Tests;

/// <summary>saas の連結アカウントを作る・替える・登録を続ける、と「決済できるか」を写さないこと (docs/saas.md の「PR 14」)</summary>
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

    [Test]
    public async Task 作ると決まった鍵と本文でプラットフォームとして呼び_行と記録を書いて登録のリンクを返す()
    {
        using var p = new AdminLoginTests.Platform();
        var (connect, stripe) = New(p);
        stripe.On(null, "/v2/core/accounts", new { id = "acct_new", @object = "v2.core.account" });
        var (_, owner) = Member(p, p.A, "owner", "owner-1");

        var (outcome, url) = await connect.Create(owner, p.A, ConnectOnboarding.None, Origin);

        await Assert.That(outcome).IsEqualTo(Admins.Outcome.Done);
        await Assert.That(url).IsEqualTo("https://connect.stripe.test/setup/x");
        await Assert.That(p.Shops.StripeAccountOf(p.A)).IsEqualTo("acct_new");
        var create = stripe.Requests[0];
        await Assert.That(create.Path).IsEqualTo("/v2/core/accounts");
        await Assert.That(create.Account).IsNull();
        await Assert.That(create.Idempotency).IsEqualTo($"noren-account-v1-{p.A}-none");
        await Assert.That(create.Version).IsEqualTo(Stripe.StripeConfiguration.ApiVersion);
        using (var body = JsonDocument.Parse(create.Body!))
        {
            var r = body.RootElement;
            await Assert.That(r.GetProperty("dashboard").GetString()).IsEqualTo("full");
            await Assert.That(r.GetProperty("identity").GetProperty("country").GetString()).IsEqualTo("jp");
            await Assert.That(r.GetProperty("configuration").GetProperty("merchant").GetProperty("capabilities").GetProperty("card_payments").GetProperty("requested").GetBoolean()).IsTrue();
            var resp = r.GetProperty("defaults").GetProperty("responsibilities");
            await Assert.That(resp.GetProperty("fees_collector").GetString()).IsEqualTo("stripe");
            await Assert.That(resp.GetProperty("losses_collector").GetString()).IsEqualTo("stripe");
            await Assert.That(r.GetProperty("metadata").GetProperty("shop").GetString()).IsEqualTo(p.A);
        }
        var link = stripe.Requests[1];
        await Assert.That(link.Path).IsEqualTo("/v2/core/account_links");
        await Assert.That(link.Account).IsNull();
        using (var body = JsonDocument.Parse(link.Body!))
        {
            var r = body.RootElement;
            await Assert.That(r.GetProperty("account").GetString()).IsEqualTo("acct_new");
            var use = r.GetProperty("use_case");
            await Assert.That(use.GetProperty("type").GetString()).IsEqualTo("account_onboarding");
            await Assert.That(use.GetProperty("account_onboarding").GetProperty("return_url").GetString()).IsEqualTo(Origin + "/admin/payments");
            await Assert.That(use.GetProperty("account_onboarding").GetProperty("refresh_url").GetString()).IsEqualTo(Origin + "/admin/payments");
            await Assert.That(use.GetProperty("account_onboarding").GetProperty("configurations")[0].GetString()).IsEqualTo("merchant");
        }
        await Assert.That(p.Scalar($"SELECT COUNT(*) FROM audit WHERE shopId = '{p.A}' AND action = 'stripe.account'")).IsEqualTo(1);
        await Assert.That(p.Scalar($"SELECT COUNT(*) FROM audit WHERE shopId = '{p.A}' AND action = 'stripe.link'")).IsEqualTo(1);
    }

    [Test]
    public async Task 送り直しと古い画面からは作らず_同じ画面から2人が押しても行は1つ()
    {
        using var p = new AdminLoginTests.Platform();
        var (connect, stripe) = New(p);
        stripe.On(null, "/v2/core/accounts", new { id = "acct_same" });
        var (_, one) = Member(p, p.A, "owner", "owner-1");
        var (_, two) = Member(p, p.A, "owner", "owner-2");

        // 同じ画面 (replaces=none) の 2 人: Stripe は同じ鍵に同じアカウントを返す。2 人目が行を書く前に 1 人目が書いた形
        await Assert.That(p.Admins.AddStripeAccount(one, p.A, "acct_same", null)).IsEqualTo(Admins.Outcome.Done);
        await Assert.That(p.Admins.AddStripeAccount(two, p.A, "acct_same", null)).IsEqualTo(Admins.Outcome.Done);
        await Assert.That(p.Scalar($"SELECT COUNT(*) FROM stripe_account WHERE shopId = '{p.A}'")).IsEqualTo(1);
        await Assert.That(p.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'stripe.account'")).IsEqualTo(1);

        // 作ったあとに none のフォームを送り直しても、Stripe を呼ばない
        var (outcome, url) = await connect.Create(two, p.A, ConnectOnboarding.None, Origin);
        await Assert.That(outcome).IsEqualTo(Admins.Outcome.Invalid);
        await Assert.That(url).IsNull();
        // 知らないアカウント・空も同じ
        await Assert.That((await connect.Create(two, p.A, "acct_other", Origin)).Outcome).IsEqualTo(Admins.Outcome.Invalid);
        await Assert.That((await connect.Create(two, p.A, null, Origin)).Outcome).IsEqualTo(Admins.Outcome.Invalid);
        await Assert.That(stripe.Requests).IsEmpty();
    }

    [Test]
    public async Task 替えると今のアカウントの鍵で新しいアカウントを作り_新しい行が今のアカウントで古い行からも店を引ける()
    {
        using var p = new AdminLoginTests.Platform();
        var (connect, stripe) = New(p);
        var (_, owner) = Member(p, p.A, "owner", "owner-1");
        p.Admins.AddStripeAccount(owner, p.A, "acct_old", null);
        stripe.On(null, "/v2/core/accounts", new { id = "acct_next" });

        var (outcome, _) = await connect.Create(owner, p.A, "acct_old", Origin);

        await Assert.That(outcome).IsEqualTo(Admins.Outcome.Done);
        await Assert.That(stripe.Requests[0].Idempotency).IsEqualTo($"noren-account-v1-{p.A}-acct_old");
        await Assert.That(p.Shops.StripeAccountOf(p.A)).IsEqualTo("acct_next");
        await Assert.That(p.Shops.ShopOfStripeAccount("acct_old")).IsEqualTo(p.A);
    }

    [Test]
    public async Task 呼んでいる間に別の人が替えたら_古い画面のアカウントは今のアカウントにしない()
    {
        using var p = new AdminLoginTests.Platform();
        var (_, owner) = Member(p, p.A, "owner", "owner-1");
        p.Admins.AddStripeAccount(owner, p.A, "acct_old", null);
        // none の画面から作ったアカウントが、別の人が acct_old を入れたあとに返った
        await Assert.That(p.Admins.AddStripeAccount(owner, p.A, "acct_late", null)).IsEqualTo(Admins.Outcome.Invalid);
        await Assert.That(p.Shops.StripeAccountOf(p.A)).IsEqualTo("acct_old");
        await Assert.That(p.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'stripe.account'")).IsEqualTo(1);
    }

    [Test]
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
            await Assert.That((await connect.Create(token, p.A, ConnectOnboarding.None, Origin)).Outcome).IsEqualTo(Admins.Outcome.Forbidden);
            await Assert.That((await connect.Link(token, p.A, Origin)).Outcome).IsEqualTo(Admins.Outcome.Forbidden);
        }
        await Assert.That(stripe.Requests).IsEmpty();
        // Stripe を呼んだあとに降ろされた人 (行を書くトランザクションで owner を確かめ直す)
        await Assert.That(p.Admins.AddStripeAccount(admin, p.A, "acct_x", null)).IsEqualTo(Admins.Outcome.Forbidden);
        await Assert.That(p.Admins.AuditStripeLink(admin, p.A, "acct_x")).IsEqualTo(Admins.Outcome.Forbidden);
        await Assert.That(p.Scalar("SELECT COUNT(*) FROM stripe_account")).IsEqualTo(0);
        await Assert.That(p.Scalar("SELECT COUNT(*) FROM audit")).IsEqualTo(0);
    }

    [Test]
    public async Task 別の店のアカウントのidは足せない()
    {
        using var p = new AdminLoginTests.Platform();
        var (_, a) = Member(p, p.A, "owner", "owner-a");
        var (_, b) = Member(p, p.B, "owner", "owner-b");
        await Assert.That(p.Admins.AddStripeAccount(b, p.B, "acct_b", null)).IsEqualTo(Admins.Outcome.Done);
        await Assert.That(p.Admins.AddStripeAccount(a, p.A, "acct_b", null)).IsEqualTo(Admins.Outcome.Forbidden);
        await Assert.That(p.Shops.StripeAccountOf(p.A)).IsNull();
        await Assert.That(p.Shops.ShopOfStripeAccount("acct_b")).IsEqualTo(p.B);
    }

    [Test]
    public async Task 登録を続けるは今のアカウントのリンクを返して記録し_アカウントが無ければ呼ばない()
    {
        using var p = new AdminLoginTests.Platform();
        var (connect, stripe) = New(p);
        var (_, owner) = Member(p, p.A, "owner", "owner-1");
        await Assert.That((await connect.Link(owner, p.A, Origin)).Outcome).IsEqualTo(Admins.Outcome.Invalid);
        await Assert.That(stripe.Requests).IsEmpty();

        p.Admins.AddStripeAccount(owner, p.A, "acct_old", null);
        p.Admins.AddStripeAccount(owner, p.A, "acct_now", "acct_old");
        var (outcome, url) = await connect.Link(owner, p.A, Origin);
        await Assert.That(outcome).IsEqualTo(Admins.Outcome.Done);
        await Assert.That(url).IsEqualTo("https://connect.stripe.test/setup/x");
        using var body = JsonDocument.Parse(stripe.Requests.Single().Body!);
        await Assert.That(body.RootElement.GetProperty("account").GetString()).IsEqualTo("acct_now");
        await Assert.That(p.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'stripe.link'")).IsEqualTo(1);
    }

    [Test]
    public async Task 決済できるかはincludeを付けて聞き_activeだけが真で_取れなければnull()
    {
        using var p = new AdminLoginTests.Platform();
        var (connect, stripe) = New(p);
        const string Q = "?include[0]=configuration.merchant";
        stripe.On(null, "/v2/core/accounts/acct_on" + Q, new { id = "acct_on", configuration = new { merchant = new { capabilities = new { card_payments = new { status = "active" } } } } });
        stripe.On(null, "/v2/core/accounts/acct_wait" + Q, new { id = "acct_wait", configuration = new { merchant = new { capabilities = new { card_payments = new { status = "restricted" } } } } });
        stripe.On(null, "/v2/core/accounts/acct_bare" + Q, new { id = "acct_bare", configuration = (object?)null });
        stripe.On(null, "/v2/core/accounts/acct_down" + Q, new { error = new { message = "boom" } }, HttpStatusCode.InternalServerError);

        await Assert.That(await connect.AcceptsPayments("acct_on")).IsTrue();
        await Assert.That(await connect.AcceptsPayments("acct_wait")).IsFalse();
        await Assert.That(await connect.AcceptsPayments("acct_bare")).IsFalse();
        await Assert.That(await connect.AcceptsPayments("acct_down")).IsNull();
        await Assert.That(stripe.Requests.All(r => r.Account is null)).IsTrue();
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

    [Test]
    public async Task saasでStripeが400で断れば注文を消して決済を受け付けていないと出す()
    {
        using var p = new AdminLoginTests.Platform();
        var stripe = new ConnectTests.Fake().On("acct_a", "/v1/checkout/sessions",
            new { error = new { type = "invalid_request_error", message = "Your account cannot currently make charges." } }, HttpStatusCode.BadRequest);
        var (start, orders) = await Buy(stripe, p, saas: true);
        var e = await Assert.That(async () => { await start(); }).Throws<SelectionException>();
        await Assert.That(e!.Message).IsEqualTo("この店は今、決済を受け付けていません");
        await Assert.That(orders.List().Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(HttpStatusCode.InternalServerError, true)]
    [Arguments(HttpStatusCode.Unauthorized, true)]
    [Arguments(HttpStatusCode.BadRequest, false)]
    public async Task ほかの断りとsingleの400は今のまま(HttpStatusCode status, bool saas)
    {
        using var p = new AdminLoginTests.Platform();
        var stripe = new ConnectTests.Fake().On(saas ? "acct_a" : null, "/v1/checkout/sessions", new { error = new { message = "no" } }, status);
        var (start, orders) = await Buy(stripe, p, saas);
        await Assert.That(async () => { await start(); }).Throws<StripeException>();
        await Assert.That(orders.List().Count).IsEqualTo(0);
    }
}

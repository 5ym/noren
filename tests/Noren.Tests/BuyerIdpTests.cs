using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Noren.Data;
using Noren.Services;

namespace Noren.Tests;

/// <summary>saas の買う人の Google・Microsoft と、アドレスでつなぐ表 (docs/saas.md の「PR 11b」)</summary>
[TestClass]
public class BuyerIdpTests
{
    const string Base = "shop.test";
    const string Auth = $"https://auth.{Base}";
    static readonly string A = $"https://a.{Base}";
    static readonly string B = $"https://b.{Base}";

    /// <summary>店のボタンから auth のアドレスの画面の IdP のボタンを押し、IdP を回って auth の戻りの応答まで</summary>
    static async Task<HttpResponseMessage> ViaIdp(BuyerAuthTests.App app, string origin, string provider)
    {
        var (url, shop, bind) = await app.Begin(origin);
        // auth の控えが無ければ、アドレスの画面に IdP のボタンが並ぶ (あれば確認の画面か黙った券。ボタンは同じ shop と bind で押せる)
        using (var page = await app.Get(url))
        {
            var html = await page.Content.ReadAsStringAsync();
            if (html.Contains("<label for=\"email\">", StringComparison.Ordinal))
                Assert.Contains($"{(provider == AdminLogin.Google ? "Google" : "Microsoft")} でログイン", html);
        }
        using var start = await app.Post($"{Auth}/buyer/oidc", ("shop", shop), ("bind", bind), ("provider", provider));
        Assert.AreEqual(302, (int)start.StatusCode);
        var idp = provider == AdminLogin.Google ? app.Google! : app.Ms!;
        var authorize = start.Headers.Location!.ToString();
        Assert.StartsWith($"{idp.Issuer}/authorize?", authorize);
        Assert.Contains("prompt=select_account", authorize);
        Assert.Contains(provider == AdminLogin.Google ? "scope=openid email" : "scope=openid profile", Uri.UnescapeDataString(authorize));
        using var back = await app.Get(authorize);
        var callback = back.Headers.Location!.ToString();
        Assert.StartsWith($"{Auth}/oidc/buyer-{provider}?", callback);
        return await app.Get(callback);
    }

    /// <summary>IdP で入り、店の控えのトークンを返す</summary>
    static async Task<string> LoginIdp(BuyerAuthTests.App app, string origin, string provider)
    {
        using var callback = await ViaIdp(app, origin, provider);
        Assert.AreEqual(302, (int)callback.StatusCode);
        var ticket = callback.Headers.Location!.ToString();
        Assert.StartsWith($"{origin}/me/complete?t=", ticket);
        return (await app.Complete(ticket))!;
    }

    static Action<Dictionary<string, object>> Gmail(string email, object? verified = null, string? hd = null) => c =>
    {
        c["email"] = email;
        c["email_verified"] = verified ?? true;
        if (hd is not null) c["hd"] = hd;
    };

    string AuthCookie(BuyerAuthTests.App app) => app.Jar[$"auth.{Base}"]["__Host-noren_buyer"];

    // ---- つなげるアドレス (§4 の表) ----

    [TestMethod]
    [DataRow("google", """{"email":"Taro@Gmail.com","email_verified":true}""", "taro@gmail.com")]
    [DataRow("google", """{"email":"taro@corp.example","email_verified":true,"hd":"Corp.Example"}""", "taro@corp.example")]
    [DataRow("google", """{"email":"taro@gmail.com","email_verified":"true"}""", null)]
    [DataRow("google", """{"email":"taro@gmail.com","email_verified":false}""", null)]
    [DataRow("google", """{"email":"taro@gmail.com"}""", null)]
    [DataRow("google", """{"email":"taro@yahoo.example","email_verified":true}""", null)]
    [DataRow("google", """{"email":"taro@corp.example","email_verified":true,"hd":"other.example"}""", null)]
    [DataRow("google", """{"email":"taro@sub.corp.example","email_verified":true,"hd":"corp.example"}""", null)]
    [DataRow("google", """{"email":"たろう@gmail.com","email_verified":true}""", null)]
    [DataRow("microsoft", """{"email":"taro@gmail.com","email_verified":true}""", null)]
    public async Task つなげるアドレスは表のときだけ(string provider, string payload, string? expected) =>
        Assert.AreEqual(expected, BuyerAuth.LinkableEmail(provider, JsonNode.Parse(payload)));

    // ---- 通しで ----

    [TestMethod]
    public async Task Googleの確かめたgmailはメールの人と同じ買う人で_初めての店の確認を書く()
    {
        await using var app = await BuyerAuthTests.App.Start(idps: true);
        var byMail = await app.Login(A, "taro@gmail.com");
        var mailBuyer = app.Buyers.Find(byMail, app.P.A)!.Id;
        app.Google!.Claims = Gmail("Taro@gmail.com");
        var token = await LoginIdp(app, B, AdminLogin.Google);
        var buyer = app.Buyers.Find(token, app.P.B)!;
        Assert.AreEqual(mailBuyer, buyer.Id);
        Assert.AreEqual("taro@gmail.com", buyer.Email);
        Assert.AreEqual(1, app.P.Scalar($"SELECT COUNT(*) FROM buyer_consent WHERE shopId = '{app.P.B}'"));
        Assert.AreEqual(1, app.P.Scalar("SELECT COUNT(*) FROM buyer_identity WHERE issuer = 'google' AND subject = 'user-1'"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task つなげないGoogleとMicrosoftはアドレスの無い買う人(bool microsoft)
    {
        await using var app = await BuyerAuthTests.App.Start(idps: true);
        await app.Login(A, "taro@gmail.com");
        var provider = microsoft ? AdminLogin.Microsoft : AdminLogin.Google;
        // Microsoft はアドレスを読まない。Google は確かめていないアドレス
        (microsoft ? app.Ms! : app.Google!).Claims = Gmail("taro@gmail.com", verified: microsoft ? true : false);
        var token = await LoginIdp(app, A, provider);
        var buyer = app.Buyers.Find(token, app.P.A)!;
        Assert.IsNull(buyer.Email);
        Assert.AreEqual(provider, buyer.Provider);
        var subject = microsoft ? $"{OidcLoginTests.FakeIdp.Tid}:{OidcLoginTests.FakeIdp.Oid}" : "user-1";
        Assert.AreEqual(1, app.P.Scalar($"SELECT COUNT(*) FROM buyer_identity WHERE issuer = '{provider}' AND subject = '{subject}' AND buyerId = {buyer.Id}"));

        // 同じ鍵は同じ買う人
        var again = await LoginIdp(app, A, provider);
        Assert.AreEqual(buyer.Id, app.Buyers.Find(again, app.P.A)!.Id);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task アドレスの無い買う人が後でgmailを確かめるとつなぐ_既にあればまとめる(bool exists)
    {
        await using var app = await BuyerAuthTests.App.Start(idps: true);
        long? mailBuyer = exists ? app.Buyers.Find(await app.Login(B, "taro@gmail.com"), app.P.B)!.Id : null;
        var first = app.Buyers.Find(await LoginIdp(app, A, AdminLogin.Google), app.P.A)!;
        Assert.IsNull(first.Email);

        app.Google!.Claims = Gmail("taro@gmail.com");
        var after = app.Buyers.Find(await LoginIdp(app, A, AdminLogin.Google), app.P.A)!;
        Assert.AreEqual("taro@gmail.com", after.Email);
        Assert.AreEqual(mailBuyer ?? first.Id, after.Id);
        // まとめた人の注文も引ける
        Assert.IsTrue(after.Keys.Contains(first.Key));
    }

    [TestMethod]
    public async Task アドレスのある買う人のアドレスは替えない()
    {
        await using var app = await BuyerAuthTests.App.Start(idps: true);
        app.Google!.Claims = Gmail("first@gmail.com");
        var first = app.Buyers.Find(await LoginIdp(app, A, AdminLogin.Google), app.P.A)!;
        app.Google.Claims = Gmail("second@gmail.com");
        var second = app.Buyers.Find(await LoginIdp(app, A, AdminLogin.Google), app.P.A)!;
        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual("first@gmail.com", second.Email);
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM buyer WHERE email = 'second@gmail.com'"));
    }

    [TestMethod]
    public async Task IdPで入ると前のauthの控えとそこから入った店の控えが消える()
    {
        await using var app = await BuyerAuthTests.App.Start(idps: true);
        var before = await app.Login(A, "x@example.test");
        var oldAuth = AuthCookie(app);
        await LoginIdp(app, B, AdminLogin.Microsoft);
        Assert.IsNull(app.Buyers.Find(before, app.P.A));
        Assert.IsNull(app.Buyers.FindAuth(oldAuth));
    }

    [TestMethod]
    public async Task 知らない_設定の無いproviderは400で_設定の無いIdPのボタンは出ない()
    {
        await using var app = await BuyerAuthTests.App.Start();
        var (url, shop, bind) = await app.Begin(A);
        using var page = await app.Get(url);
        var html = await page.Content.ReadAsStringAsync();
        Assert.DoesNotContain("でログイン</button>", html);
        foreach (var provider in new[] { "google", "microsoft", "apple", "" })
        {
            using var res = await app.Post($"{Auth}/buyer/oidc", ("shop", shop), ("bind", bind), ("provider", provider));
            Assert.AreEqual(HttpStatusCode.BadRequest, res.StatusCode);
        }
        // 店か bind が違えば IdP へ行かない
        await using var withIdps = await BuyerAuthTests.App.Start(idps: true);
        var (_, s2, b2) = await withIdps.Begin(A);
        using var badShop = await withIdps.Post($"{Auth}/buyer/oidc", ("shop", "nope"), ("bind", b2), ("provider", "google"));
        Assert.AreEqual(HttpStatusCode.BadRequest, badShop.StatusCode);
        using var badBind = await withIdps.Post($"{Auth}/buyer/oidc", ("shop", s2), ("bind", "x"), ("provider", "google"));
        Assert.AreEqual(HttpStatusCode.BadRequest, badBind.StatusCode);
        // 他所からの POST は 403
        using var cross = await withIdps.Send(HttpMethod.Post, $"{Auth}/buyer/oidc", r =>
        {
            r.Headers.Add("Origin", A);
            r.Content = new FormUrlEncodedContent([new("shop", s2), new("bind", b2), new("provider", "google")]);
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, cross.StatusCode);
    }

    [TestMethod]
    public async Task 署名の崩れたトークンは403で控えを作らない()
    {
        await using var app = await BuyerAuthTests.App.Start(idps: true);
        app.Google!.Token = t => t[..^4] + "AAAA";
        using var res = await ViaIdp(app, A, AdminLogin.Google);
        Assert.AreEqual(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM session"));
    }

    [TestMethod]
    public async Task アドレスの無い買う人の確認の画面はIdPの名前を出す()
    {
        await using var app = await BuyerAuthTests.App.Start(idps: true);
        await LoginIdp(app, A, AdminLogin.Microsoft);
        var (url, _, _) = await app.Begin(B);
        using var page = await app.Get(url);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Microsoft のアカウント</strong>でログインします", html);
        Assert.Contains("別のアカウントでログインする", html);
    }

    // ---- アドレスをつなぐ (b) ----

    /// <summary>店の「メールアドレスをつなぐ」から auth の画面へ。auth の /buyer の URL と shop と bind</summary>
    static async Task<(string Url, string Shop, string Bind)> BeginLink(BuyerAuthTests.App app, string origin)
    {
        using var res = await app.Post(origin + "/me/start", ("link", "1"));
        Assert.AreEqual(303, (int)res.StatusCode);
        var url = res.Headers.Location!.ToString();
        Assert.EndsWith("&link=1", url);
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
        return (url, q["shop"]!, q["bind"]!);
    }

    /// <summary>つなぐためのアドレスを送り、コードを入れた応答</summary>
    static async Task<HttpResponseMessage> LinkByCode(BuyerAuthTests.App app, string shop, string bind, string email)
    {
        using var sent = await app.Post($"{Auth}/buyer/email", ("shop", shop), ("bind", bind), ("link", "1"), ("email", email), ("cf-turnstile-response", "ok"));
        Assert.AreEqual(HttpStatusCode.OK, sent.StatusCode);
        Assert.StartsWith("メールアドレスの確認", app.Mail.Sent[^1].Subject);
        var code = Regex.Match(app.Mail.Sent[^1].Text, @"コード: (\d{6})").Groups[1].Value;
        return await app.Post($"{Auth}/buyer/code", ("shop", shop), ("bind", bind), ("link", "1"), ("code", code));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task 十分のうちならアドレスをつなぐ_既にあればまとめる(bool exists)
    {
        await using var app = await BuyerAuthTests.App.Start(idps: true);
        long? mailBuyer = exists ? app.Buyers.Find(await app.Login(B, "taro@example.test"), app.P.B)!.Id : null;
        var ms = app.Buyers.Find(await LoginIdp(app, A, AdminLogin.Microsoft), app.P.A)!;
        Assert.IsTrue(Buyers.CanLink(ms));

        var (url, shop, bind) = await BeginLink(app, A);
        using (var page = await app.Get(url))
        {
            Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("Microsoft のアカウント</strong>にメールアドレスをつなぎ", await page.Content.ReadAsStringAsync());
        }
        using var done = await LinkByCode(app, shop, bind, "taro@example.test");
        Assert.AreEqual(303, (int)done.StatusCode);
        var token = await app.Complete(done.Headers.Location!.ToString());
        var linked = app.Buyers.Find(token, app.P.A)!;
        Assert.AreEqual("taro@example.test", linked.Email);
        Assert.AreEqual(mailBuyer ?? ms.Id, linked.Id);
        Assert.IsTrue(linked.Keys.Contains(ms.Key));
        // つないだあとも Microsoft で同じ人
        var again = app.Buyers.Find(await LoginIdp(app, A, AdminLogin.Microsoft), app.P.A)!;
        Assert.AreEqual(linked.Id, again.Id);
    }

    [TestMethod]
    public async Task 十分を過ぎた_アドレスのある_違う買う人のauthの控えではつながない()
    {
        await using var app = await BuyerAuthTests.App.Start(idps: true);
        var ms = app.Buyers.Find(await LoginIdp(app, A, AdminLogin.Microsoft), app.P.A)!;
        var (url, shop, bind) = await BeginLink(app, A);
        // 確認を始めたあとで 10 分を過ぎる
        using (var sent = await app.Post($"{Auth}/buyer/email", ("shop", shop), ("bind", bind), ("link", "1"), ("email", "late@example.test"), ("cf-turnstile-response", "ok")))
            Assert.AreEqual(HttpStatusCode.OK, sent.StatusCode);
        var code = Regex.Match(app.Mail.Sent[^1].Text, @"コード: (\d{6})").Groups[1].Value;
        app.P.Exec("UPDATE session SET createdAt = createdAt - 11 * 60 * 1000 WHERE kind = 'auth'");
        using var late = await app.Post($"{Auth}/buyer/code", ("shop", shop), ("bind", bind), ("link", "1"), ("code", code));
        Assert.AreEqual(HttpStatusCode.BadRequest, late.StatusCode);
        Assert.Contains("アドレスをつなげませんでした", await late.Content.ReadAsStringAsync());
        // メールの人にも替えない
        Assert.AreEqual(0, app.P.Scalar("SELECT COUNT(*) FROM buyer WHERE email = 'late@example.test'"));
        // 店の /me も auth の画面も、もうつなぐ欄を出さない
        Assert.IsFalse(Buyers.CanLink(app.Buyers.Find(app.Jar[$"a.{Base}"]["__Host-noren_buyer"], app.P.A)!));
        using (var page = await app.Get(url)) Assert.AreEqual(HttpStatusCode.BadRequest, page.StatusCode);
        using (var post = await app.Post($"{Auth}/buyer/email", ("shop", shop), ("bind", bind), ("link", "1"), ("email", "late@example.test"), ("cf-turnstile-response", "ok")))
            Assert.AreEqual(HttpStatusCode.BadRequest, post.StatusCode);

        // アドレスのある買う人の auth の控え (別のブラウザで)
        app.Jar.Clear();
        await app.Login(A, "has@example.test");
        var (url2, _, _) = await BeginLink(app, A);
        using (var page = await app.Get(url2)) Assert.AreEqual(HttpStatusCode.BadRequest, page.StatusCode);

        // linkBuyerId と違う買う人の auth の控え
        var other = app.Buyers.Find(await LoginIdp(app, A, AdminLogin.Google), app.P.A)!;
        Assert.IsNull(app.Buyers.LinkAuth(AuthCookie(app), ms.Id, "x@example.test", app.P.A));
        Assert.IsNotNull(app.Buyers.LinkAuth(AuthCookie(app), other.Id, "x@example.test", app.P.A));
    }

    [TestMethod]
    public async Task 黙った券で後から入った店でも十分はauthの控えの時刻で数える()
    {
        await using var app = await BuyerAuthTests.App.Start(idps: true);
        await LoginIdp(app, A, AdminLogin.Microsoft);
        app.P.Exec("UPDATE session SET createdAt = createdAt - 11 * 60 * 1000 WHERE kind = 'auth'");
        // a には確かめてあるので、もう一度ボタンを押すと黙って新しい店の控えができる
        var (url, _, _) = await app.Begin(A);
        using var silent = await app.Get(url);
        Assert.AreEqual(302, (int)silent.StatusCode);
        var token = await app.Complete(silent.Headers.Location!.ToString());
        Assert.IsFalse(Buyers.CanLink(app.Buyers.Find(token, app.P.A)!));
    }

    // ---- アドレスの無いときの確認と控え (4・5) ----

    [TestMethod]
    [DataRow("link")]
    [DataRow("google")]
    [DataRow("merge")]
    public async Task アドレスの無いときの確認と別のブラウザの控えはアドレスをつなぐと消える(string how)
    {
        await using var app = await BuyerAuthTests.App.Start(idps: true);
        if (how == "merge") await app.Login(A, "taro@gmail.com");
        app.Jar.Clear();
        // ブラウザ 1 (スマホ): Google (アドレス無し) で b にも入る
        await LoginIdp(app, A, AdminLogin.Google);
        var (bUrl, bShop, bBind) = await app.Begin(B);
        using (var consent = await app.Get(bUrl)) Assert.AreEqual(HttpStatusCode.OK, consent.StatusCode);
        using (var ok = await app.Post($"{Auth}/buyer/consent", ("shop", bShop), ("bind", bBind)))
            Assert.IsNotNull(await app.Complete(ok.Headers.Location!.ToString()));
        var phone = app.Jar.ToDictionary(kv => kv.Key, kv => new Dictionary<string, string>(kv.Value));
        var phoneB = phone[$"b.{Base}"]["__Host-noren_buyer"];
        var phoneAuth = phone[$"auth.{Base}"]["__Host-noren_buyer"];
        var buyerId = app.Buyers.Find(phoneB, app.P.B)!.Id;

        // ブラウザ 2 (PC): a でアドレスをつなぐ
        app.Jar.Clear();
        if (how == "link")
        {
            await LoginIdp(app, A, AdminLogin.Google);
            var (_, shop, bind) = await BeginLink(app, A);
            using var done = await LinkByCode(app, shop, bind, "taro@example.test");
            Assert.AreEqual(303, (int)done.StatusCode);
        }
        else
        {
            app.Google!.Claims = Gmail("taro@gmail.com");
            await LoginIdp(app, A, AdminLogin.Google);
        }

        // スマホの b の店の控えと auth の控えは通らない
        Assert.IsNull(app.Buyers.Find(phoneB, app.P.B));
        Assert.IsNull(app.Buyers.FindAuth(phoneAuth));
        // b への確認は消え (a のものは残る)、b はまた確認の画面になる
        Assert.AreEqual(0, app.P.Scalar($"SELECT COUNT(*) FROM buyer_consent WHERE buyerId = {buyerId} AND shopId = '{app.P.B}'"));
        var (url, _, _) = await app.Begin(B);
        using var page = await app.Get(url);
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("を知らせてログインします", await page.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task 消えたauthの控えでは確認も券も書かない()
    {
        await using var app = await BuyerAuthTests.App.Start(idps: true);
        await LoginIdp(app, A, AdminLogin.Microsoft);
        var auth = app.Buyers.FindAuth(AuthCookie(app))!;
        var tickets = app.P.Scalar("SELECT COUNT(*) FROM login_ticket");
        app.Buyers.EndAuth(AuthCookie(app));
        Assert.IsNull(app.Buyers.IssueTicket(app.P.B, Sessions.Hash("x"), auth, consent: true));
        Assert.AreEqual(0, app.P.Scalar($"SELECT COUNT(*) FROM buyer_consent WHERE shopId = '{app.P.B}'"));
        Assert.AreEqual(tickets, app.P.Scalar("SELECT COUNT(*) FROM login_ticket"));
    }
}

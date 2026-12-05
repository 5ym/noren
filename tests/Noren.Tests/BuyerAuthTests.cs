using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Noren.Data;
using Noren.Endpoints;
using Noren.Services;

namespace Noren.Tests;

/// <summary>saas の買う人の auth. (docs/saas.md の「PR 11a」)。Turnstile・メールの確認・auth の控え・初めての店の確認・券</summary>
public class BuyerAuthTests
{
    const string Base = "shop.test";
    const string Auth = $"https://auth.{Base}";
    static readonly string A = $"https://a.{Base}";
    static readonly string B = $"https://b.{Base}";

    /// <summary>偽の siteverify。答えの値で結果を決める (ok だけが通る)</summary>
    internal sealed class FakeSiteverify : HttpMessageHandler
    {
        public int Calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var form = await request.Content!.ReadAsStringAsync(ct);
            var response = Uri.UnescapeDataString(Regex.Match(form, "response=([^&]*)").Groups[1].Value);
            if (response == "down") throw new HttpRequestException("unreachable");
            var (success, action, host) = response switch
            {
                "ok" => (true, TurnstileConfig.Action, $"auth.{Base}"),
                "ok-report" => (true, TurnstileConfig.ReportAction, $"auth.{Base}"),
                "bad-action" => (true, "other", $"auth.{Base}"),
                "bad-host" => (true, TurnstileConfig.Action, "evil.test"),
                _ => (false, TurnstileConfig.Action, $"auth.{Base}"),
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"success":{{(success ? "true" : "false")}},"action":"{{action}}","hostname":"{{host}}"}"""),
            };
        }
    }

    internal sealed class FakeMail : IMailSender
    {
        public List<MailMessage> Sent { get; } = [];

        public Task Send(MailMessage message, CancellationToken ct = default)
        {
            lock (Sent) Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    internal sealed class App : IAsyncDisposable
    {
        public required AdminLoginTests.Platform P { get; init; }
        public required WebApplication Web { get; init; }
        public required HttpClient Client { get; init; }
        public required FakeMail Mail { get; init; }
        public required FakeSiteverify Siteverify { get; init; }
        /// <summary>偽の Google と偽の Microsoft (買う人の IdP。Start(idps: true) のときだけ)</summary>
        public OidcLoginTests.FakeIdp? Google { get; init; }
        public OidcLoginTests.FakeIdp? Ms { get; init; }
        public Buyers Buyers => P.Shops.Buyers;
        /// <summary>Host ごとのクッキー (Set-Cookie をそのまま覚える)</summary>
        public Dictionary<string, Dictionary<string, string>> Jar { get; } = [];
        public List<string> SetCookies { get; } = [];

        public static async Task<App> Start(bool turnstile = true, bool idps = false)
        {
            var p = new AdminLoginTests.Platform();
            var mail = new FakeMail();
            var verify = new FakeSiteverify();
            var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Host.UseDefaultServiceProvider(o => { o.ValidateScopes = true; o.ValidateOnBuild = true; });
            b.Services.AddNorenShop(p.Shops);
            var single = new OidcConfig();
            b.Services.AddNorenOidc(single);
            b.Services.AddAdminLogin(p.Config, single);
            var config = turnstile ? new TurnstileConfig("site-key", "secret", "https://verify.test/siteverify") : null;
            OidcLoginTests.FakeIdp? google = null, ms = null;
            if (idps)
            {
                google = await OidcLoginTests.FakeIdp.Start();
                ms = await OidcLoginTests.FakeIdp.Start(microsoft: true);
            }
            b.Services.AddSaasBuyerLogin(p.Config, config, null,
                google is null ? null : new AdminIdp(AdminLogin.Google, google.Issuer, OidcLoginTests.ClientId, OidcLoginTests.ClientSecret),
                ms is null ? null : new AdminIdp(AdminLogin.Microsoft, ms.Issuer, OidcLoginTests.ClientId, OidcLoginTests.ClientSecret));
            if (config is not null)
            {
                // 後に入れたものが使われる
                b.Services.AddSingleton(new Turnstile(config, new HttpClient(verify), p.Config.AuthHost, NullLogger<Turnstile>.Instance));
                b.Services.AddKeyedSingleton<IMailSender>(PlatformMail.Key, mail);
            }
            var web = b.Build();
            web.UseFrameDeny();
            web.UseAuthHost(p.Config);
            web.UseShop();
            web.UseCrossOriginGuard();
            web.UseAuthentication();
            web.UseAuthGate();
            web.MapAuth(p.Config);
            web.MapBuyerHandoff(p.Config);
            web.MapGet("/admin/{**rest}", () => "admin page");
            await web.StartAsync();
            return new App { P = p, Web = web, Mail = mail, Siteverify = verify, Google = google, Ms = ms, Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) };
        }

        public async Task<HttpResponseMessage> Send(HttpMethod method, string url, Action<HttpRequestMessage>? edit = null)
        {
            var u = new Uri(url);
            // 偽の IdP はそのまま、店と auth は 127.0.0.1 へ (Host ヘッダを付けて)
            var local = u.Host.EndsWith(Base, StringComparison.Ordinal);
            using var req = new HttpRequestMessage(method, local ? new Uri(Web.Urls.First() + u.PathAndQuery) : u);
            if (local) req.Headers.Host = u.Host;
            if (local && Jar.TryGetValue(u.Host, out var jar) && jar.Count > 0)
                req.Headers.Add("Cookie", string.Join("; ", jar.Select(kv => $"{kv.Key}={kv.Value}")));
            edit?.Invoke(req);
            var res = await Client.SendAsync(req);
            if (local && res.Headers.TryGetValues("Set-Cookie", out var cookies))
            {
                var j = Jar.TryGetValue(u.Host, out var found) ? found : Jar[u.Host] = [];
                foreach (var c in cookies)
                {
                    if (u.Host.StartsWith("auth.", StringComparison.Ordinal)) SetCookies.Add(c);
                    var pair = c.Split(';')[0];
                    var eq = pair.IndexOf('=', StringComparison.Ordinal);
                    var (name, value) = (pair[..eq], pair[(eq + 1)..]);
                    if (value == "" || c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)) j.Remove(name);
                    else j[name] = value;
                }
            }
            return res;
        }

        public Task<HttpResponseMessage> Get(string url) => Send(HttpMethod.Get, url, r => r.Headers.Add("Sec-Fetch-Dest", "document"));

        /// <summary>同じ origin からのフォームの POST</summary>
        public Task<HttpResponseMessage> Post(string url, params (string, string)[] form) => Send(HttpMethod.Post, url, r =>
        {
            r.Headers.Add("Origin", new Uri(url).GetLeftPart(UriPartial.Authority));
            r.Content = new FormUrlEncodedContent(form.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2)));
        });

        /// <summary>店のログインのボタン。auth の /buyer の URL と、そこに載る shop と bind</summary>
        public async Task<(string Url, string Shop, string Bind)> Begin(string origin)
        {
            using var res = await Post(origin + "/me/start");
            await Assert.That((int)res.StatusCode).IsEqualTo(303);
            var url = res.Headers.Location!.ToString();
            await Assert.That(url).StartsWith($"{Auth}/buyer?");
            var q = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
            return (url, q["shop"]!, q["bind"]!);
        }

        /// <summary>アドレスを送り、届いたメールのコードを返す</summary>
        public async Task<string> SendMail(string shop, string bind, string email, string turnstile = "ok")
        {
            using var res = await Post($"{Auth}/buyer/email", ("shop", shop), ("bind", bind), ("email", email), ("cf-turnstile-response", turnstile));
            await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(await res.Content.ReadAsStringAsync()).Contains("メールを送りました");
            return Regex.Match(Mail.Sent[^1].Text, @"コード: (\d{6})").Groups[1].Value;
        }

        /// <summary>券の URL を店で使う。店の控えのトークンを返す (外れなら null)</summary>
        public async Task<string?> Complete(string ticketUrl)
        {
            using var res = await Get(ticketUrl);
            if (res.StatusCode != HttpStatusCode.Found) return null;
            await Assert.That(res.Headers.Location!.ToString()).IsEqualTo("/me");
            return Jar[new Uri(ticketUrl).Host]["__Host-noren_buyer"];
        }

        /// <summary>店のボタンからコードで入り、店の控えのトークンを返す</summary>
        public async Task<string> Login(string origin, string email)
        {
            var (url, shop, bind) = await Begin(origin);
            using var page = await Get(url);
            await Assert.That(page.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var code = await SendMail(shop, bind, email);
            using var done = await Post($"{Auth}/buyer/code", ("shop", shop), ("bind", bind), ("code", code));
            await Assert.That((int)done.StatusCode).IsEqualTo(303);
            var ticket = done.Headers.Location!.ToString();
            await Assert.That(ticket).StartsWith($"{origin}/me/complete?t=");
            return (await Complete(ticket))!;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Web.DisposeAsync();
            P.Dispose();
            if (Google is not null) await Google.DisposeAsync();
            if (Ms is not null) await Ms.DisposeAsync();
        }
    }

    // ---- Turnstile ----

    [Test]
    [Arguments("fail")]
    [Arguments("bad-action")]
    [Arguments("bad-host")]
    [Arguments("down")]
    [Arguments("")]
    [Arguments("long")]
    public async Task Turnstileが通らなければ確認を作らずメールも送らない(string answer)
    {
        await using var app = await App.Start();
        var (_, shop, bind) = await app.Begin(A);
        var value = answer == "long" ? new string('x', 2049) : answer;
        using var res = await app.Post($"{Auth}/buyer/email", ("shop", shop), ("bind", bind), ("email", "x@example.test"), ("cf-turnstile-response", value));
        await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await res.Content.ReadAsStringAsync()).Contains("確認できませんでした");
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM login_challenge")).IsEqualTo(0);
        await Assert.That(app.Mail.Sent.Count).IsEqualTo(0);
        // 空と長すぎる答えは Cloudflare に聞かない
        if (answer is "" or "long") await Assert.That(app.Siteverify.Calls).IsEqualTo(0);
    }

    [Test]
    public async Task Turnstileの設定()
    {
        var local = new SaasConfig("localhost:4176", "c.db", "shops");
        var prod = new SaasConfig("shop.example", "c.db", "shops");
        Func<string, string?> Env(params (string, string)[] kv) => n => kv.FirstOrDefault(p => p.Item1 == n).Item2;
        await Assert.That(TurnstileConfig.From(Env(), prod)).IsNull();
        await Assert.That(() => TurnstileConfig.From(Env(("TURNSTILE_SITE_KEY", "s")), prod)).Throws<InvalidOperationException>();
        await Assert.That(() => TurnstileConfig.From(Env(("TURNSTILE_SECRET_KEY", "k")), prod)).Throws<InvalidOperationException>();
        await Assert.That(TurnstileConfig.From(Env(("TURNSTILE_SITE_KEY", "s"), ("TURNSTILE_SECRET_KEY", "k")), prod)!.VerifyUrl).IsEqualTo(TurnstileConfig.DefaultVerifyUrl);
        // 偽の検証は localhost のときだけ
        var fake = Env(("TURNSTILE_SITE_KEY", "s"), ("TURNSTILE_SECRET_KEY", "k"), ("TURNSTILE_VERIFY_URL", "http://127.0.0.1:1/v"));
        await Assert.That(() => TurnstileConfig.From(fake, prod)).Throws<InvalidOperationException>();
        await Assert.That(TurnstileConfig.From(fake, local)!.VerifyUrl).IsEqualTo("http://127.0.0.1:1/v");
    }

    [Test]
    public async Task Turnstileが無ければ店のログインもauthの窓口も404()
    {
        await using var app = await App.Start(turnstile: false);
        using var start = await app.Post(A + "/me/start");
        await Assert.That(start.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var auth = await app.Get($"{Auth}/buyer?shop={app.P.A}&bind={Sessions.Hash("x")}");
        await Assert.That(auth.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    // ---- 通しで ----

    [Test]
    public async Task コードで入ると店の控えができ_初めての店の確認と渡した記録が残る()
    {
        await using var app = await App.Start();
        var token = await app.Login(A, "Taro@Example.test");
        var buyer = app.Buyers.Find(token, app.P.A);
        await Assert.That(buyer!.Email).IsEqualTo("taro@example.test");
        await Assert.That(app.P.Scalar($"SELECT COUNT(*) FROM buyer_consent WHERE shopId = '{app.P.A}'")).IsEqualTo(1);
        await Assert.That(app.P.Scalar($"SELECT COUNT(*) FROM provision_log WHERE shopId = '{app.P.A}'")).IsEqualTo(1);
        // 店の控えは a だけ (b では引けない)。auth の控えは店の Host では通らない
        await Assert.That(app.Buyers.Find(token, app.P.B)).IsNull();
        await Assert.That(app.Buyers.Find(app.Jar[$"auth.{Base}"]["__Host-noren_buyer"], app.P.A)).IsNull();
        // 買う人の控えで管理画面には入れない
        using var admin = await app.Get(A + "/admin");
        await Assert.That((int)admin.StatusCode).IsNotEqualTo(200);
        // auth の Set-Cookie はみな __Host- で Secure
        await Assert.That(app.SetCookies.Count).IsGreaterThan(0);
        foreach (var c in app.SetCookies)
        {
            await Assert.That(c).StartsWith("__Host-");
            await Assert.That(c.ToLowerInvariant()).Contains("secure");
            await Assert.That(c.ToLowerInvariant()).Contains("path=/");
        }
    }

    [Test]
    public async Task リンクでも入れる_別のブラウザでは入れない()
    {
        await using var app = await App.Start();
        var (_, shop, bind) = await app.Begin(A);
        await app.SendMail(shop, bind, "link@example.test");
        var link = Regex.Match(app.Mail.Sent[^1].Text, $@"{Regex.Escape(Auth)}/buyer/link\?t=(\S+)").Groups[1].Value;
        using var page = await app.Get($"{Auth}/buyer/link?t={link}");
        await Assert.That(page.StatusCode).IsEqualTo(HttpStatusCode.OK);
        // 開くだけでは使われない
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM session")).IsEqualTo(0);

        // 別のブラウザ (auth の bind のクッキーが無い)
        var saved = new Dictionary<string, string>(app.Jar[$"auth.{Base}"]);
        app.Jar[$"auth.{Base}"].Clear();
        using var other = await app.Post($"{Auth}/buyer/link", ("t", link));
        await Assert.That(other.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        app.Jar[$"auth.{Base}"] = saved;

        using var done = await app.Post($"{Auth}/buyer/link", ("t", link));
        await Assert.That((int)done.StatusCode).IsEqualTo(303);
        var token = await app.Complete(done.Headers.Location!.ToString());
        await Assert.That(app.Buyers.Find(token, app.P.A)!.Email).IsEqualTo("link@example.test");
    }

    [Test]
    public async Task 初めての店は確かめてから_確かめた店は黙って入れる()
    {
        await using var app = await App.Start();
        await app.Login(A, "x@example.test");
        var tickets = app.P.Scalar("SELECT COUNT(*) FROM login_ticket");

        // b は初めて: 確認の画面で、券を出さない
        var (url, shop, bind) = await app.Begin(B);
        using var consent = await app.Get(url);
        await Assert.That(consent.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var html = await consent.Content.ReadAsStringAsync();
        await Assert.That(html).Contains("知らせてログインする");
        await Assert.That(html).Contains("x@example.test");
        await Assert.That(html).Contains($"b.{Base}");
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM login_ticket")).IsEqualTo(tickets);

        using var ok = await app.Post($"{Auth}/buyer/consent", ("shop", shop), ("bind", bind));
        await Assert.That((int)ok.StatusCode).IsEqualTo(303);
        var tokenB = await app.Complete(ok.Headers.Location!.ToString());
        await Assert.That(app.Buyers.Find(tokenB, app.P.B)!.Email).IsEqualTo("x@example.test");

        // b からログアウトせずにもう一度: 黙って券が出る
        var (again, _, _) = await app.Begin(B);
        using var silent = await app.Get(again);
        await Assert.That((int)silent.StatusCode).IsEqualTo(302);
        await Assert.That(silent.Headers.Location!.ToString()).StartsWith($"{B}/me/complete?t=");
        await Assert.That(await app.Complete(silent.Headers.Location!.ToString())).IsNotNull();
        await Assert.That(app.P.Scalar($"SELECT COUNT(*) FROM provision_log WHERE shopId = '{app.P.B}'")).IsEqualTo(2);
    }

    [Test]
    public async Task 券は別の店_別のbind_種類の違う口では使えない()
    {
        await using var app = await App.Start();
        await app.Login(A, "x@example.test");

        // a の券を b で
        var (url, _, _) = await app.Begin(A);
        using (var silent = await app.Get(url))
        {
            var ticket = silent.Headers.Location!.ToString();
            app.Jar[$"b.{Base}"] = new(app.Jar[$"a.{Base}"]);
            await Assert.That(await app.Complete(ticket.Replace(A, B, StringComparison.Ordinal))).IsNull();
            // 外れた券は消えている
            await Assert.That(await app.Complete(ticket)).IsNull();
        }

        // 別のブラウザ (店の handoff のクッキーが無い) に券を渡す
        (url, _, _) = await app.Begin(A);
        using (var silent = await app.Get(url))
        {
            app.Jar[$"a.{Base}"].Remove("__Host-noren_handoff");
            await Assert.That(await app.Complete(silent.Headers.Location!.ToString())).IsNull();
        }

        // 買う人の券で管理者の控えにならない
        (url, _, _) = await app.Begin(A);
        using (var silent = await app.Get(url))
        {
            var t = silent.Headers.Location!.ToString().Replace("/me/complete", "/login/complete", StringComparison.Ordinal);
            using var admin = await app.Get(t);
            await Assert.That(admin.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        }

        // 管理者の券で買う人の控えにならない
        var bind = Rand.Token();
        app.Jar[$"a.{Base}"]["__Host-noren_handoff"] = bind;
        var adminTicket = app.P.Admins.IssueTicket(app.P.A, Sessions.Hash(bind), app.P.Admins.SignedIn("google", "g", ""));
        await Assert.That(await app.Complete($"{A}/me/complete?t={adminTicket}")).IsNull();

        // 画像などから踏ませても使えない
        (url, _, _) = await app.Begin(A);
        using var img = await app.Send(HttpMethod.Get, url, r => r.Headers.Add("Sec-Fetch-Dest", "image"));
        await Assert.That(img.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task 券のあとに別のアドレスへ替えると_その券では入れない()
    {
        await using var app = await App.Start();
        await app.Login(A, "x@example.test");
        var (url, shop, bind) = await app.Begin(A);
        using var silent = await app.Get(url);
        using var logout = await app.Post($"{Auth}/buyer/logout", ("shop", shop), ("bind", bind));
        await Assert.That(logout.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await logout.Content.ReadAsStringAsync()).Contains("ログインのメールを送る");
        await Assert.That(await app.Complete(silent.Headers.Location!.ToString())).IsNull();
        // 前の店の控えも消えている (共用の端末で人が替わったとき)
        await Assert.That(app.Buyers.Find(app.Jar[$"a.{Base}"]["__Host-noren_buyer"], app.P.A)).IsNull();
    }

    [Test]
    public async Task 店でログアウトするとauthの控えとほかの店の控えも消える()
    {
        await using var app = await App.Start();
        var tokenA = await app.Login(A, "x@example.test");
        var (url, shop, bind) = await app.Begin(B);
        using (await app.Get(url)) { }
        using var ok = await app.Post($"{Auth}/buyer/consent", ("shop", shop), ("bind", bind));
        var tokenB = await app.Complete(ok.Headers.Location!.ToString());

        app.Buyers.SignOut(tokenA);
        await Assert.That(app.Buyers.Find(tokenA, app.P.A)).IsNull();
        await Assert.That(app.Buyers.Find(tokenB, app.P.B)).IsNull();
        await Assert.That(app.Buyers.FindAuth(app.Jar[$"auth.{Base}"]["__Host-noren_buyer"])).IsNull();
        // 次に押すとアドレスの欄 (黙って入れない)
        (url, _, _) = await app.Begin(A);
        using var page = await app.Get(url);
        await Assert.That(await page.Content.ReadAsStringAsync()).Contains("ログインのメールを送る");
    }

    [Test]
    public async Task 別の店で頼んだコードでは入れない()
    {
        await using var app = await App.Start();
        var (_, shopA, bindA) = await app.Begin(A);
        var code = await app.SendMail(shopA, bindA, "x@example.test");
        var (urlB, shopB, bindB) = await app.Begin(B);
        // b の画面にはコードの欄を出さない
        using var page = await app.Get(urlB);
        await Assert.That(await page.Content.ReadAsStringAsync()).DoesNotContain("6 桁のコード");
        using var wrong = await app.Post($"{Auth}/buyer/code", ("shop", shopB), ("bind", bindB), ("code", code));
        await Assert.That(wrong.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        // まちがいにも数えず、a ではそのまま使える
        using var ok = await app.Post($"{Auth}/buyer/code", ("shop", shopA), ("bind", bindA), ("code", code));
        await Assert.That((int)ok.StatusCode).IsEqualTo(303);
    }

    [Test]
    public async Task ログインを押し直してもbindは替わらず_待っているコードで入れる()
    {
        await using var app = await App.Start();
        var (_, shop, bind) = await app.Begin(A);
        var code = await app.SendMail(shop, bind, "x@example.test");
        var (url, _, bind2) = await app.Begin(A);
        await Assert.That(bind2).IsEqualTo(bind);
        using var page = await app.Get(url);
        await Assert.That(await page.Content.ReadAsStringAsync()).Contains("6 桁のコード");
        using var done = await app.Post($"{Auth}/buyer/code", ("shop", shop), ("bind", bind), ("code", code));
        await Assert.That(await app.Complete(done.Headers.Location!.ToString())).IsNotNull();
    }

    [Test]
    public async Task authの他所からのPOSTと_形の違う始まりは断る()
    {
        await using var app = await App.Start();
        var (_, shop, bind) = await app.Begin(A);
        // 店 (same-site) のページからの POST
        using var cross = await app.Send(HttpMethod.Post, $"{Auth}/buyer/email", r =>
        {
            r.Headers.Add("Origin", A);
            r.Content = new FormUrlEncodedContent([new("shop", shop), new("bind", bind), new("email", "x@example.test"), new("cf-turnstile-response", "ok")]);
        });
        await Assert.That(cross.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var none = await app.Send(HttpMethod.Post, $"{Auth}/buyer/consent", r =>
            r.Content = new FormUrlEncodedContent([new("shop", shop), new("bind", bind)]));
        await Assert.That(none.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(app.Mail.Sent.Count).IsEqualTo(0);

        using var unknown = await app.Get($"{Auth}/buyer?shop=nope&bind={bind}");
        await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var badBind = await app.Get($"{Auth}/buyer?shop={shop}&bind=short");
        await Assert.That(badBind.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var other = await app.Get($"{Auth}/buyer/other");
        await Assert.That(other.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    // ---- 上限 (DB) ----

    [Test]
    public async Task 店の上限は店ごとに数える()
    {
        using var p = new AdminLoginTests.Platform();
        var bind = Sessions.Hash("b");
        for (var i = 0; i < 100; i++)
            await Assert.That(p.Shops.Buyers.Start($"u{i}@example.test", null, null, p.A, bind).Send).IsTrue();
        await Assert.That(p.Shops.Buyers.Start("next@example.test", null, null, p.A, bind).Send).IsFalse();
        // 別の店のログインは止まらない
        await Assert.That(p.Shops.Buyers.Start("next@example.test", null, null, p.B, bind).Send).IsTrue();
    }

    [Test]
    public async Task ログインのメールは全部の店で1時間1000通まで()
    {
        using var p = new AdminLoginTests.Platform();
        var bind = Sessions.Hash("b");
        // ほかの店の確認を 999 行 (1 時間のうち)。上限は店を問わずに数える (docs/saas.md の「PR 16」)
        using (var c = new Db(p.Config.ControlPath, Migrations.Control).Open())
            for (var i = 0; i < 999; i++)
                c.Execute("INSERT INTO login_challenge (id, email, bindHash, failures, createdAt, expiresAt, shopId) VALUES (@id, @email, @id, 0, @now, @now, @shop)",
                    new { id = $"x{i}", email = $"x{i}@example.test", now = Clock.Now(), shop = $"other{i % 50}" });
        await Assert.That(p.Shops.Buyers.Start("u@example.test", null, null, p.A, bind).Send).IsTrue();
        await Assert.That(p.Shops.Buyers.Start("v@example.test", null, null, p.B, bind).Send).IsFalse();
        // single (店の無い確認) は数えない
        await Assert.That(p.Shops.Buyers.Start("w@example.test", null).Send).IsTrue();
    }
}

public class PlatformMailTests
{
    sealed class ListLogger : ILogger<PlatformMail>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }

    [Test]
    public async Task 中身はlocalhostのときだけ出し_宛先はいつも出さない()
    {
        var message = new MailMessage("buyer@example.test", "ログインのご案内 | a.shop.example", "コード: 123456");
        foreach (var (domain, shown) in new[] { ("localhost:4176", true), ("shop.example", false) })
        {
            var log = new ListLogger();
            await new PlatformMail(new SaasConfig(domain, "c.db", "shops"), log).Send(message);
            var text = string.Join("\n", log.Lines);
            await Assert.That(text.Contains("123456", StringComparison.Ordinal)).IsEqualTo(shown).Because(domain);
            await Assert.That(text).DoesNotContain("buyer@example.test");
        }
    }
}

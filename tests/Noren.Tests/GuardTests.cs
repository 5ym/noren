using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Noren.Data;
using Noren.Endpoints;

namespace Noren.Tests;

/// <summary>クッキーの名前と属性・枠の禁止・他所からの要求を断る門 (docs/saas.md の「PR 9」)</summary>
public class GuardTests
{
    const string Base = "shop.test";
    const string ShopA = "https://a.shop.test";

    sealed class App : IAsyncDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "noren-tests", Guid.NewGuid().ToString("N"));
        public WebApplication Web { get; private set; } = null!;
        public HttpClient Client { get; private set; } = null!;

        /// <summary>入口と門だけのアプリ。saas なら店 a と b を作る</summary>
        public static async Task<App> Start(bool saas)
        {
            var app = new App();
            Directory.CreateDirectory(app.Dir);
            IShopResolver resolver;
            if (saas)
            {
                var shops = Shops.Open(new SaasConfig(Base, Path.Combine(app.Dir, "control.db"), Path.Combine(app.Dir, "shops")), NullLogger<Shops>.Instance);
                shops.Create("a");
                shops.Create("b");
                resolver = shops;
            }
            else
            {
                resolver = new SingleShop(new Db(Path.Combine(app.Dir, "noren.db")), Path.Combine(app.Dir, "products"));
            }
            var b = WebApplication.CreateSlimBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Services.AddNorenShop(resolver);
            var web = b.Build();
            web.UseFrameDeny();
            web.UseShop();
            web.UseCrossOriginGuard();
            foreach (var method in new[] { "POST", "PUT", "DELETE" })
                web.MapMethods("/act", [method], () => "ok");
            web.MapPost("/api/stripe/webhook", () => "ok");
            web.MapGet("/staff/square", () => "ok");
            web.MapGet("/login/callback", () => "ok");
            web.MapGet("/me/oidc/callback", () => "ok");
            web.MapGet("/", () => "ok");
            web.MapGet("/cookie", (HttpContext http) =>
            {
                http.SetCookie(Buyers.Cookie, "v", TimeSpan.FromMinutes(1));
                http.DeleteCookie(Buyers.BindCookie);
                return http.ReadCookie(Sessions.Cookie) ?? "";
            });
            await web.StartAsync();
            app.Web = web;
            app.Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(web.Urls.First()) };
            return app;
        }

        public async Task<HttpResponseMessage> Send(HttpMethod method, string path, string host = "a." + Base, params (string Name, string Value)[] headers)
        {
            using var req = new HttpRequestMessage(method, path);
            req.Headers.Host = host;
            foreach (var (name, value) in headers) req.Headers.TryAddWithoutValidation(name, value);
            return await Client.SendAsync(req);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Web.DisposeAsync();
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

    static async Task FrameDenied(HttpResponseMessage res)
    {
        await Assert.That(res.Headers.GetValues("X-Frame-Options").Single()).IsEqualTo("DENY");
        await Assert.That(res.Headers.GetValues("Content-Security-Policy").Single()).IsEqualTo("frame-ancestors 'none'");
    }

    [Test]
    public async Task 枠の禁止は店の画面にも入口の404にもhealthにも付く()
    {
        await using (var saas = await App.Start(saas: true))
        {
            foreach (var (host, path, status) in new[] { ("a." + Base, "/", HttpStatusCode.OK), ("nobody." + Base, "/", HttpStatusCode.NotFound), (Base, "/api/health", HttpStatusCode.OK) })
            {
                using var res = await saas.Send(HttpMethod.Get, path, host);
                await Assert.That(res.StatusCode).IsEqualTo(status).Because(host + path);
                await FrameDenied(res);
            }
        }
        await using var single = await App.Start(saas: false);
        using var page = await single.Send(HttpMethod.Get, "/", "localhost");
        await FrameDenied(page);
    }

    [Test]
    public async Task saasの状態を変える要求は同じoriginだけが通る()
    {
        await using var app = await App.Start(saas: true);
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete })
        {
            async Task Expect(HttpStatusCode status, string because, params (string, string)[] headers)
            {
                using var res = await app.Send(method, "/act", headers: headers);
                await Assert.That(res.StatusCode).IsEqualTo(status).Because($"{method} {because}");
            }
            await Expect(HttpStatusCode.OK, "同じ origin", ("Origin", ShopA));
            await Expect(HttpStatusCode.OK, "Origin が無く same-origin", ("Sec-Fetch-Site", "same-origin"));
            await Expect(HttpStatusCode.Forbidden, "別の店", ("Origin", "https://b.shop.test"));
            await Expect(HttpStatusCode.Forbidden, "http の同じ名前", ("Origin", "http://a.shop.test"));
            await Expect(HttpStatusCode.Forbidden, "null", ("Origin", "null"), ("Sec-Fetch-Site", "same-origin"));
            await Expect(HttpStatusCode.Forbidden, "Origin が無く same-site", ("Sec-Fetch-Site", "same-site"));
            await Expect(HttpStatusCode.Forbidden, "どちらも無い");
        }
        // Stripe の Webhook はサーバーからの要求 (中で署名を確かめる)
        using var hook = await app.Send(HttpMethod.Post, "/api/stripe/webhook");
        await Assert.That(hook.StatusCode).IsEqualTo(HttpStatusCode.OK);
        // GET はそのまま
        using var get = await app.Send(HttpMethod.Get, "/");
        await Assert.That(get.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task saasのGETで状態を変える口は画面の読み込みだけ()
    {
        await using var app = await App.Start(saas: true);
        foreach (var path in new[] { "/staff/square", "/STAFF/Square", "/staff/square/", "/login/callback", "/me/oidc/callback", "/Login/Callback/" })
        {
            using (var image = await app.Send(HttpMethod.Get, path, headers: ("Sec-Fetch-Dest", "image")))
                await Assert.That(image.StatusCode).IsEqualTo(HttpStatusCode.Forbidden).Because(path);
            // Fetch Metadata の無い古いブラウザ: Square の戻りは断り、OIDC の戻りは state と PKCE に任せて通す
            using (var none = await app.Send(HttpMethod.Get, path))
                await Assert.That(none.StatusCode).IsEqualTo(path.Contains("square", StringComparison.OrdinalIgnoreCase) ? HttpStatusCode.Forbidden : HttpStatusCode.OK).Because(path);
            using var doc = await app.Send(HttpMethod.Get, path, headers: ("Sec-Fetch-Dest", "document"));
            await Assert.That(doc.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(path);
        }
    }

    [Test]
    public async Task singleは今のまま通る()
    {
        await using var app = await App.Start(saas: false);
        using var post = await app.Send(HttpMethod.Post, "/act", "localhost");
        await Assert.That(post.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var square = await app.Send(HttpMethod.Get, "/staff/square", "localhost", ("Sec-Fetch-Dest", "image"));
        await Assert.That(square.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task saasのクッキーは__Host_でhttpでもSecure_singleは今の名前()
    {
        await using (var saas = await App.Start(saas: true))
        {
            using var res = await saas.Send(HttpMethod.Get, "/cookie", headers: ("Cookie", "__Host-noren_session=s; noren_session=plain"));
            await Assert.That(await res.Content.ReadAsStringAsync()).IsEqualTo("s");
            var set = res.Headers.GetValues("Set-Cookie").ToList();
            await Assert.That(set.Count).IsEqualTo(2);
            foreach (var c in set)
            {
                await Assert.That(c).StartsWith("__Host-");
                await Assert.That(c).Contains("secure");
                await Assert.That(c).Contains("path=/");
                await Assert.That(c).DoesNotContain("domain");
            }
        }
        await using var single = await App.Start(saas: false);
        using var plain = await single.Send(HttpMethod.Get, "/cookie", "localhost", ("Cookie", "noren_session=plain"));
        await Assert.That(await plain.Content.ReadAsStringAsync()).IsEqualTo("plain");
        foreach (var c in plain.Headers.GetValues("Set-Cookie"))
        {
            await Assert.That(c).StartsWith("noren_");
            await Assert.That(c).DoesNotContain("secure");
        }
    }
}

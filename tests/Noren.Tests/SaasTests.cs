using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Noren.Data;
using Noren.Domain;
using Noren.Endpoints;
using Noren.Services;

namespace Noren.Tests;

/// <summary>saas の店 (docs/saas.md の「PR 8」)。Host から店を決め、店をまたいで見えないこと</summary>
[TestClass]
public class SaasTests
{
    public TestContext TestContext { get; set; } = null!;

    const string Base = "shop.test";

    /// <summary>一時フォルダの control と SHOPS_DIR</summary>
    sealed class Platform : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "noren-tests", Guid.NewGuid().ToString("N"));
        public SaasConfig Config { get; }
        public Shops Shops { get; }

        public Platform(string baseDomain = Base)
        {
            Directory.CreateDirectory(Dir);
            Config = new SaasConfig(baseDomain, Path.Combine(Dir, "control.db"), Path.Combine(Dir, "shops"));
            Shops = Shops.Open(Config, NullLogger<Shops>.Instance);
        }

        public ShopContext Open(string id) => Shops.ForBackground(id, "test");

        public void Dispose()
        {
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

    /// <summary>アプリと同じ入口と公開の URL に、今の店の商品名と origin を返す口を足して上げる</summary>
    static async Task<(WebApplication App, HttpClient Client)> Start(Shops shops)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Host.UseDefaultServiceProvider(o => { o.ValidateScopes = true; o.ValidateOnBuild = true; });
        b.Services.AddNorenShop(shops);
        var app = b.Build();
        app.UseShop();
        app.MapPublic();
        app.MapGet("/name", (HttpContext http, Products products, Settings settings) =>
            $"{settings.Shop().Name}|{products.Get("same")?.Name}|{Site.Origin(http.Request)}");
        await app.StartAsync();
        return (app, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.First()) });
    }

    static async Task<HttpResponseMessage> Get(HttpClient client, string host, string path)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Host = host;
        return await client.SendAsync(req);
    }

    static Orders.NewOrder Paid(ProductView p) => new()
    {
        Channel = Channel.Online,
        Method = "card",
        Status = Status.Paid,
        Email = "same@example.test",
        Items = [new Orders.NewItem(p.Slug, p.Name, p.Kind, null, null, p.Price, 1)],
    };

    [TestMethod]
    public async Task 二つの店はHostごとに分かれ_別の店の商品と画像とダウンロードは404()
    {
        using var p = new Platform();
        var a = p.Open(p.Shops.Create("a"));
        var b = p.Open(p.Shops.Create("b"));
        var productsA = new Products(a.Db, a.ProductsDir);
        var productsB = new Products(b.Db, b.ProductsDir);
        productsA.Create("same", "店 A の商品", "100", null);
        productsB.Create("same", "店 B の商品", "200", null);
        productsA.Create("only-a", "A だけ", "100", null);
        await productsA.SaveImage("only-a", "image/png", 3, new MemoryStream("png"u8.ToArray()), TestContext.CancellationToken);
        await productsA.SaveFile("same", "a.zip", new MemoryStream("a"u8.ToArray()), TestContext.CancellationToken);
        new Settings(a.Db).Save(k => k == "name" ? "店 A" : null);
        new Settings(b.Db).Save(k => k == "name" ? "店 B" : null);
        var orderA = new Orders(a.Db).Create(Paid(productsA.Get("same")!));

        var (app, client) = await Start(p.Shops);
        await using var _ = app;
        using var __ = client;

        Assert.AreEqual("店 A|店 A の商品|https://a.shop.test", await (await Get(client, "a.shop.test", "/name")).Content.ReadAsStringAsync());
        Assert.AreEqual("店 B|店 B の商品|https://b.shop.test", await (await Get(client, "B.Shop.Test", "/name")).Content.ReadAsStringAsync());
        var image = productsA.ListImages("only-a")[0];
        Assert.AreEqual(HttpStatusCode.OK, (await Get(client, "a.shop.test", $"/products/only-a/images/{image}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Get(client, "b.shop.test", $"/products/only-a/images/{image}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Get(client, "a.shop.test", $"/dl/{orderA.Token}/same/a.zip")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Get(client, "b.shop.test", $"/dl/{orderA.Token}/same/a.zip")).StatusCode);
        // 店の置き場は id で分かれる
        Assert.AreNotEqual(b.ProductsDir, a.ProductsDir);
        Assert.IsTrue(File.Exists(Path.Combine(p.Config.ShopsDir, a.Id, "noren.db")));
    }

    [TestMethod]
    public async Task 店にならないHostは404で_healthだけはどのHostでも答える()
    {
        using var p = new Platform();
        p.Shops.Create("a");
        var (app, client) = await Start(p.Shops);
        await using var _ = app;
        using var __ = client;
        foreach (var host in new[] { "shop.test", "auth.shop.test", "x.a.shop.test", "a.shop.test.", "a.shop.test:8080", "nobody.shop.test", "a.evil.test", "a-shop.test" })
        {
            using var res = await Get(client, host, "/name");
            Assert.AreEqual(HttpStatusCode.NotFound, res.StatusCode, host);
            Assert.AreEqual("Not Found", await res.Content.ReadAsStringAsync(), host);
        }
        Assert.AreEqual(HttpStatusCode.OK, (await Get(client, "nobody.shop.test", "/api/health")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Get(client, "a.shop.test", "/name")).StatusCode);
    }

    [TestMethod]
    public async Task 古いslugは正式なoriginへパスとクエリを保って301()
    {
        using var p = new Platform();
        var id = p.Shops.Create("old");
        p.Shops.Rename(id, "new");
        var (app, client) = await Start(p.Shops);
        await using var _ = app;
        using var __ = client;
        using var res = await Get(client, "old.shop.test", "/items/x%20y?q=1&r=%E3%81%82");
        Assert.AreEqual(HttpStatusCode.MovedPermanently, res.StatusCode);
        Assert.AreEqual("https://new.shop.test/items/x%20y?q=1&r=%E3%81%82", res.Headers.Location!.OriginalString);
        Assert.IsTrue(res.Headers.CacheControl?.NoStore);
        Assert.AreEqual(HttpStatusCode.OK, (await Get(client, "new.shop.test", "/name")).StatusCode);
    }

    [TestMethod]
    public void Hostの判定はbaseのportまで合わせ_localhostだけhttp()
    {
        using var p = new Platform("localhost:4176");
        p.Shops.Create("a");
        Assert.AreEqual("http://a.localhost:4176", p.Shops.Find("a.localhost:4176", "/").Shop?.Origin);
        Assert.IsNull(p.Shops.Find("a.localhost", "/").Shop);
        Assert.IsNull(p.Shops.Find("a.localhost:4177", "/").Shop);
        Assert.IsNull(p.Shops.Find("localhost:4176", "/").Shop);
    }

    [TestMethod]
    public void slugの形と予約語()
    {
        foreach (var ok in new[] { "a", "a1", "my-shop", "0", new string('a', 32) })
            Assert.IsTrue(Shops.ValidSlug(ok), ok);
        foreach (var ng in new[] { "", "-a", "a-", "xn--abc", "a--b", "A", "a.b", "a_b", "a\n", new string('a', 33), "www", "auth", "api", "app", "account", "admin", "mail", "static" })
            Assert.IsFalse(Shops.ValidSlug(ng), ng);
        using var p = new Platform();
        Assert.Throws<ShopException>(() => p.Shops.Create("auth"));
    }

    [TestMethod]
    public void 一度使ったslugは別の店に渡さない()
    {
        using var p = new Platform();
        var a = p.Shops.Create("a");
        var b = p.Shops.Create("b");
        Assert.Throws<ShopException>(() => p.Shops.Create("a"));
        p.Shops.Rename(a, "a2");
        // 替えたあとも、古い slug は別の店の作成にも名前替えにも使えない
        Assert.Throws<ShopException>(() => p.Shops.Create("a"));
        Assert.Throws<ShopException>(() => p.Shops.Rename(b, "a"));
        Assert.AreEqual("https://a2.shop.test/", p.Shops.Find("a.shop.test", "/").RedirectTo);
        // 自分の古い slug には戻れる
        p.Shops.Rename(a, "a");
        Assert.AreEqual(a, p.Shops.Find("a.shop.test", "/").Shop?.Id);
        Assert.AreEqual("https://a.shop.test/x", p.Shops.Find("a2.shop.test", "/x").RedirectTo);
    }

    [TestMethod]
    public void ForBackgroundは知らない店で例外()
    {
        using var p = new Platform();
        var id = p.Shops.Create("a");
        Assert.AreEqual("https://a.shop.test", p.Shops.ForBackground(id, "test").Origin);
        Assert.Throws<ShopException>(() => p.Shops.ForBackground("0123456789abcdef0123456789abcdef", "test"));
        Assert.Throws<ShopException>(() => p.Shops.ForBackground("../x", "test"));
        Assert.Throws<ShopException>(() => p.Shops.ForBackground(id + "\n", "test"));
        // 同じ店の Db はプロセスで 1 つ
        Assert.AreSame(p.Shops.Find("a.shop.test", "/").Shop!.Db, p.Shops.ForBackground(id, "test").Db);
    }

    [TestMethod]
    public void saasの設定()
    {
        static Func<string, string?> Env(params (string Key, string Value)[] values) =>
            name => values.FirstOrDefault(v => v.Key == name).Value;

        Assert.IsNull(SaasConfig.From(Env()));
        Assert.IsNull(SaasConfig.From(Env(("NOREN_MODE", "single"))));
        Assert.Throws<InvalidOperationException>(() => SaasConfig.From(Env(("NOREN_MODE", "multi"))));
        Assert.Throws<InvalidOperationException>(() => SaasConfig.From(Env(("NOREN_MODE", "saas"))));
        foreach (var bad in new[] { "https://shop.test", "shop.test\n", "shop.test/", "Shop.test", "shop.test.", ".shop.test", "shop..test" })
            Assert.Throws<InvalidOperationException>(() => SaasConfig.From(Env(("NOREN_MODE", "saas"), ("SAAS_BASE_DOMAIN", bad))), bad);
        foreach (var name in SaasConfig.Unsplit)
            Assert.Contains(name, Assert.Throws<InvalidOperationException>(() => SaasConfig.From(WithMail(Env(("NOREN_MODE", "saas"), ("SAAS_BASE_DOMAIN", "shop.test"), (name, "x"))))).Message, name);
        var config = SaasConfig.From(WithMail(Env(("NOREN_MODE", "saas"), ("SAAS_BASE_DOMAIN", "shop.test"), ("DB_PATH", "/data/noren.db"))))!;
        Assert.AreEqual(Path.GetFullPath("/data/shops"), config.ShopsDir);
        Assert.AreEqual(Path.GetFullPath("/data/control.db"), config.ControlPath);
        Assert.AreEqual("https", config.Scheme);
        Assert.AreEqual("mail.test", config.MailFromDomain);
        Assert.AreEqual("Noren", config.ServiceName);
        // 偽の Stripe の向き先は localhost だけ
        Assert.Contains("STRIPE_API_URL", Assert.Throws<InvalidOperationException>(() => SaasConfig.From(WithMail(Env(("NOREN_MODE", "saas"), ("SAAS_BASE_DOMAIN", "shop.test"), ("STRIPE_API_URL", "http://fake"))))).Message);
        Assert.IsNotNull(SaasConfig.From(WithMail(Env(("NOREN_MODE", "saas"), ("SAAS_BASE_DOMAIN", "localhost:5000"), ("STRIPE_API_URL", "http://fake")))));
    }

    /// <summary>saas の起動に要るメールの設定 (docs/saas.md の「PR 16」)。テストの環境の既定</summary>
    internal static string? MailEnv(string name) => name switch
    {
        "MAIL_FROM_DOMAIN" => "mail.test",
        "SERVICE_NAME" => "Noren",
        "SMTP_HOST" => "email-smtp.test",
        "SMTP_USER" => "user",
        "SMTP_PASSWORD" => "secret",
        _ => null,
    };

    static Func<string, string?> WithMail(Func<string, string?> env) => name => env(name) ?? MailEnv(name);

    [TestMethod]
    public void saasのメールの設定()
    {
        // 上書きする値 (null は「無い」)
        static Func<string, string?> Env(string domain, params (string Key, string? Value)[] values) => name =>
            name switch
            {
                "NOREN_MODE" => "saas",
                "SAAS_BASE_DOMAIN" => domain,
                _ => values.Any(v => v.Key == name) ? values.First(v => v.Key == name).Value : MailEnv(name),
            };

        Assert.IsNotNull(SaasConfig.From(Env("shop.test")));
        foreach (var name in new[] { "MAIL_FROM_DOMAIN", "SERVICE_NAME", "SMTP_HOST", "SMTP_USER", "SMTP_PASSWORD" })
            Assert.Throws<InvalidOperationException>(() => SaasConfig.From(Env("shop.test", (name, null))), name);
        foreach (var bad in new[] { "Mail.test", "mail.test:25", "mail.test.", "https://mail.test", "shop.test", "mail.shop.test" })
            Assert.Throws<InvalidOperationException>(() => SaasConfig.From(Env("shop.test", ("MAIL_FROM_DOMAIN", bad))), bad);
        // SAAS_BASE_DOMAIN が送信ドメインの下なのはよい
        Assert.IsNotNull(SaasConfig.From(Env("shop.mail.test")));
        foreach (var bad in new[] { " ", new string('a', 65), "a\nb" })
            Assert.Throws<InvalidOperationException>(() => SaasConfig.From(Env("shop.test", ("SERVICE_NAME", bad))));
        Assert.Throws<InvalidOperationException>(() => SaasConfig.From(Env("shop.test", ("SMTP_STARTTLS", "false"))));
        Assert.Throws<InvalidOperationException>(() => SaasConfig.From(Env("shop.test", ("SMTP_PORT", "2465"))));
        Assert.IsNotNull(SaasConfig.From(Env("shop.test", ("SMTP_PORT", "465"))));
        // MAIL_FROM は今も受けない
        Assert.Throws<InvalidOperationException>(() => SaasConfig.From(Env("shop.test", ("MAIL_FROM", "a@mail.test"))));
        // localhost は SMTP_* が無くてよく (標準出力)、平文と任意の port を受ける
        var local = SaasConfig.From(Env("localhost:4176", ("SMTP_HOST", null), ("SMTP_USER", null), ("SMTP_PASSWORD", null)))!;
        Assert.IsTrue(local.Local);
        Assert.IsNotNull(SaasConfig.From(Env("localhost:4176", ("SMTP_STARTTLS", "false"), ("SMTP_PORT", "4175"))));
    }
}

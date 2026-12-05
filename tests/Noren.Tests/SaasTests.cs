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
public class SaasTests
{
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

    [Test]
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
        await productsA.SaveImage("only-a", "image/png", 3, new MemoryStream("png"u8.ToArray()), default);
        await productsA.SaveFile("same", "a.zip", new MemoryStream("a"u8.ToArray()), default);
        new Settings(a.Db).Save(k => k == "name" ? "店 A" : null);
        new Settings(b.Db).Save(k => k == "name" ? "店 B" : null);
        var orderA = new Orders(a.Db).Create(Paid(productsA.Get("same")!));

        var (app, client) = await Start(p.Shops);
        await using var _ = app;
        using var __ = client;

        await Assert.That(await (await Get(client, "a.shop.test", "/name")).Content.ReadAsStringAsync()).IsEqualTo("店 A|店 A の商品|https://a.shop.test");
        await Assert.That(await (await Get(client, "B.Shop.Test", "/name")).Content.ReadAsStringAsync()).IsEqualTo("店 B|店 B の商品|https://b.shop.test");
        var image = productsA.ListImages("only-a")[0];
        await Assert.That((await Get(client, "a.shop.test", $"/products/only-a/images/{image}")).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await Get(client, "b.shop.test", $"/products/only-a/images/{image}")).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await Get(client, "a.shop.test", $"/dl/{orderA.Token}/same/a.zip")).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await Get(client, "b.shop.test", $"/dl/{orderA.Token}/same/a.zip")).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        // 店の置き場は id で分かれる
        await Assert.That(a.ProductsDir).IsNotEqualTo(b.ProductsDir);
        await Assert.That(File.Exists(Path.Combine(p.Config.ShopsDir, a.Id, "noren.db"))).IsTrue();
    }

    [Test]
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
            await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.NotFound).Because(host);
            await Assert.That(await res.Content.ReadAsStringAsync()).IsEqualTo("Not Found").Because(host);
        }
        await Assert.That((await Get(client, "nobody.shop.test", "/api/health")).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await Get(client, "a.shop.test", "/name")).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task 古いslugは正式なoriginへパスとクエリを保って301()
    {
        using var p = new Platform();
        var id = p.Shops.Create("old");
        p.Shops.Rename(id, "new");
        var (app, client) = await Start(p.Shops);
        await using var _ = app;
        using var __ = client;
        using var res = await Get(client, "old.shop.test", "/items/x%20y?q=1&r=%E3%81%82");
        await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.MovedPermanently);
        await Assert.That(res.Headers.Location!.OriginalString).IsEqualTo("https://new.shop.test/items/x%20y?q=1&r=%E3%81%82");
        await Assert.That(res.Headers.CacheControl?.NoStore).IsTrue();
        await Assert.That((await Get(client, "new.shop.test", "/name")).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task Hostの判定はbaseのportまで合わせ_localhostだけhttp()
    {
        using var p = new Platform("localhost:4176");
        p.Shops.Create("a");
        await Assert.That(p.Shops.Find("a.localhost:4176", "/").Shop?.Origin).IsEqualTo("http://a.localhost:4176");
        await Assert.That(p.Shops.Find("a.localhost", "/").Shop).IsNull();
        await Assert.That(p.Shops.Find("a.localhost:4177", "/").Shop).IsNull();
        await Assert.That(p.Shops.Find("localhost:4176", "/").Shop).IsNull();
    }

    [Test]
    public async Task slugの形と予約語()
    {
        foreach (var ok in new[] { "a", "a1", "my-shop", "0", new string('a', 32) })
            await Assert.That(Shops.ValidSlug(ok)).IsTrue().Because(ok);
        foreach (var ng in new[] { "", "-a", "a-", "xn--abc", "a--b", "A", "a.b", "a_b", "a\n", new string('a', 33), "www", "auth", "api", "app", "account", "admin", "mail", "static" })
            await Assert.That(Shops.ValidSlug(ng)).IsFalse().Because(ng);
        using var p = new Platform();
        await Assert.That(() => p.Shops.Create("auth")).Throws<ShopException>();
    }

    [Test]
    public async Task 一度使ったslugは別の店に渡さない()
    {
        using var p = new Platform();
        var a = p.Shops.Create("a");
        var b = p.Shops.Create("b");
        await Assert.That(() => p.Shops.Create("a")).Throws<ShopException>();
        p.Shops.Rename(a, "a2");
        // 替えたあとも、古い slug は別の店の作成にも名前替えにも使えない
        await Assert.That(() => p.Shops.Create("a")).Throws<ShopException>();
        await Assert.That(() => p.Shops.Rename(b, "a")).Throws<ShopException>();
        await Assert.That(p.Shops.Find("a.shop.test", "/").RedirectTo).IsEqualTo("https://a2.shop.test/");
        // 自分の古い slug には戻れる
        p.Shops.Rename(a, "a");
        await Assert.That(p.Shops.Find("a.shop.test", "/").Shop?.Id).IsEqualTo(a);
        await Assert.That(p.Shops.Find("a2.shop.test", "/x").RedirectTo).IsEqualTo("https://a.shop.test/x");
    }

    [Test]
    public async Task ForBackgroundは知らない店で例外()
    {
        using var p = new Platform();
        var id = p.Shops.Create("a");
        await Assert.That(p.Shops.ForBackground(id, "test").Origin).IsEqualTo("https://a.shop.test");
        await Assert.That(() => p.Shops.ForBackground("0123456789abcdef0123456789abcdef", "test")).Throws<ShopException>();
        await Assert.That(() => p.Shops.ForBackground("../x", "test")).Throws<ShopException>();
        await Assert.That(() => p.Shops.ForBackground(id + "\n", "test")).Throws<ShopException>();
        // 同じ店の Db はプロセスで 1 つ
        await Assert.That(p.Shops.ForBackground(id, "test").Db).IsSameReferenceAs(p.Shops.Find("a.shop.test", "/").Shop!.Db);
    }

    [Test]
    public async Task saasの設定()
    {
        static Func<string, string?> Env(params (string Key, string Value)[] values) =>
            name => values.FirstOrDefault(v => v.Key == name).Value;

        await Assert.That(SaasConfig.From(Env())).IsNull();
        await Assert.That(SaasConfig.From(Env(("NOREN_MODE", "single")))).IsNull();
        await Assert.That(() => SaasConfig.From(Env(("NOREN_MODE", "multi")))).Throws<InvalidOperationException>();
        await Assert.That(() => SaasConfig.From(Env(("NOREN_MODE", "saas")))).Throws<InvalidOperationException>();
        foreach (var bad in new[] { "https://shop.test", "shop.test\n", "shop.test/", "Shop.test", "shop.test.", ".shop.test", "shop..test" })
            await Assert.That(() => SaasConfig.From(Env(("NOREN_MODE", "saas"), ("SAAS_BASE_DOMAIN", bad)))).Throws<InvalidOperationException>().Because(bad);
        foreach (var name in SaasConfig.Unsplit)
            await Assert.That(() => SaasConfig.From(WithMail(Env(("NOREN_MODE", "saas"), ("SAAS_BASE_DOMAIN", "shop.test"), (name, "x"))))).Throws<InvalidOperationException>().WithMessageContaining(name).Because(name);
        var config = SaasConfig.From(WithMail(Env(("NOREN_MODE", "saas"), ("SAAS_BASE_DOMAIN", "shop.test"), ("DB_PATH", "/data/noren.db"))))!;
        await Assert.That(config.ShopsDir).IsEqualTo(Path.GetFullPath("/data/shops"));
        await Assert.That(config.ControlPath).IsEqualTo(Path.GetFullPath("/data/control.db"));
        await Assert.That(config.Scheme).IsEqualTo("https");
        await Assert.That(config.MailFromDomain).IsEqualTo("mail.test");
        await Assert.That(config.ServiceName).IsEqualTo("Noren");
        // 偽の Stripe の向き先は localhost だけ
        await Assert.That(() => SaasConfig.From(WithMail(Env(("NOREN_MODE", "saas"), ("SAAS_BASE_DOMAIN", "shop.test"), ("STRIPE_API_URL", "http://fake"))))).Throws<InvalidOperationException>().WithMessageContaining("STRIPE_API_URL");
        await Assert.That(SaasConfig.From(WithMail(Env(("NOREN_MODE", "saas"), ("SAAS_BASE_DOMAIN", "localhost:5000"), ("STRIPE_API_URL", "http://fake"))))).IsNotNull();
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

    [Test]
    public async Task saasのメールの設定()
    {
        // 上書きする値 (null は「無い」)
        static Func<string, string?> Env(string domain, params (string Key, string? Value)[] values) => name =>
            name switch
            {
                "NOREN_MODE" => "saas",
                "SAAS_BASE_DOMAIN" => domain,
                _ => values.Any(v => v.Key == name) ? values.First(v => v.Key == name).Value : MailEnv(name),
            };

        await Assert.That(SaasConfig.From(Env("shop.test"))).IsNotNull();
        foreach (var name in new[] { "MAIL_FROM_DOMAIN", "SERVICE_NAME", "SMTP_HOST", "SMTP_USER", "SMTP_PASSWORD" })
            await Assert.That(() => SaasConfig.From(Env("shop.test", (name, null)))).Throws<InvalidOperationException>().Because(name);
        foreach (var bad in new[] { "Mail.test", "mail.test:25", "mail.test.", "https://mail.test", "shop.test", "mail.shop.test" })
            await Assert.That(() => SaasConfig.From(Env("shop.test", ("MAIL_FROM_DOMAIN", bad)))).Throws<InvalidOperationException>().Because(bad);
        // SAAS_BASE_DOMAIN が送信ドメインの下なのはよい
        await Assert.That(SaasConfig.From(Env("shop.mail.test"))).IsNotNull();
        foreach (var bad in new[] { " ", new string('a', 65), "a\nb" })
            await Assert.That(() => SaasConfig.From(Env("shop.test", ("SERVICE_NAME", bad)))).Throws<InvalidOperationException>();
        await Assert.That(() => SaasConfig.From(Env("shop.test", ("SMTP_STARTTLS", "false")))).Throws<InvalidOperationException>();
        await Assert.That(() => SaasConfig.From(Env("shop.test", ("SMTP_PORT", "2465")))).Throws<InvalidOperationException>();
        await Assert.That(SaasConfig.From(Env("shop.test", ("SMTP_PORT", "465")))).IsNotNull();
        // MAIL_FROM は今も受けない
        await Assert.That(() => SaasConfig.From(Env("shop.test", ("MAIL_FROM", "a@mail.test")))).Throws<InvalidOperationException>();
        // localhost は SMTP_* が無くてよく (標準出力)、平文と任意の port を受ける
        var local = SaasConfig.From(Env("localhost:4176", ("SMTP_HOST", null), ("SMTP_USER", null), ("SMTP_PASSWORD", null)))!;
        await Assert.That(local.Local).IsTrue();
        await Assert.That(SaasConfig.From(Env("localhost:4176", ("SMTP_STARTTLS", "false"), ("SMTP_PORT", "4175")))).IsNotNull();
    }
}

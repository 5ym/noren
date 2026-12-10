using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Noren.Data;
using Noren.Domain;
using Noren.Services;

namespace Noren.Tests;

/// <summary>
/// 店のデータを DI にリクエストごと (scoped) に入れ、今の店 (ShopContext) からしか DB を受け取れないこと (docs/saas.md の 1)。
/// SaaS で店が増えたときに、別の店のデータが混ざらないための土台。
/// </summary>
public class ShopContextTests
{
    /// <summary>店のデータを使う型。全部 scoped で、DI から Db を直接受け取れないこと。</summary>
    static readonly Type[] ShopData =
    [
        typeof(ShopContext), typeof(Products), typeof(Settings), typeof(Orders), typeof(Sessions),
        typeof(Downloads), typeof(Deliverer), typeof(Checkout), typeof(Webhook), typeof(IMailSender),
    ];

    /// <summary>入口 (UseShop) が店を置いたリクエストと同じ形のスコープを作る</summary>
    static IServiceScope Scope(ServiceProvider sp, ShopContext shop)
    {
        var scope = sp.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        shop.Attach(http);
        sp.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
        return scope;
    }

    static ServiceCollection Services(IShopResolver resolver)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNorenShop(resolver);
        return services;
    }

    static ServiceProvider Build(IServiceCollection services) =>
        services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

    [Test]
    public async Task 店のデータは全部scopedで_Dbそのものは入っていない()
    {
        using var f = new Fixture();
        var services = Services(new SingleShop(f.Db, Path.Combine(f.Dir, "products")));
        foreach (var type in ShopData)
        {
            var found = services.Where(d => d.ServiceType == type).ToList();
            await Assert.That(found.Count).IsEqualTo(1).Because(type.Name);
            await Assert.That(found[0].Lifetime).IsEqualTo(ServiceLifetime.Scoped).Because(type.Name);
        }
        await Assert.That(services.Any(d => d.ServiceType == typeof(Db))).IsFalse();
        using var sp = Build(services);
        await Assert.That(sp.GetService<Db>()).IsNull();
    }

    [Test]
    public async Task SingleShopはHostに依らずいつも同じ店を返す()
    {
        using var f = new Fixture();
        var single = new SingleShop(f.Db, Path.Combine(f.Dir, "products"));
        var a = new DefaultHttpContext();
        a.Request.Host = new HostString("shop.example");
        var b = new DefaultHttpContext();
        b.Request.Host = new HostString("evil.example");
        var first = single.Find(a.Request).Shop;
        await Assert.That(single.Find(b.Request).Shop).IsSameReferenceAs(first);
        await Assert.That(first!.Db).IsSameReferenceAs(f.Db);
        await Assert.That(single.ForBackground(ShopContext.DefaultId, "test")).IsSameReferenceAs(first);
        await Assert.That(() => single.ForBackground("other", "test")).Throws<ShopException>();
    }

    [Test]
    public async Task 入口が店を置いていないリクエストでは店のデータを作らない()
    {
        using var f = new Fixture();
        using var sp = Build(Services(new SingleShop(f.Db, Path.Combine(f.Dir, "products"))));
        using var scope = sp.CreateScope();
        sp.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        await Assert.That(() => scope.ServiceProvider.GetRequiredService<Orders>()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task singletonが店のデータを掴んでいない()
    {
        // ValidateOnBuild と ValidateScopes は、singleton が scoped を受け取る登録があると Build で落ちる
        using var f = new Fixture();
        using var sp = Build(Services(new SingleShop(f.Db, Path.Combine(f.Dir, "products"))));
        // 外 (root) から店のデータを取ろうとすると断られる。リクエストの外で店のデータに触る道が無い
        await Assert.That(() => sp.GetRequiredService<Orders>()).Throws<InvalidOperationException>();
        using var scope = Scope(sp, new SingleShop(f.Db, Path.Combine(f.Dir, "products")).Current);
        foreach (var type in ShopData)
        {
            await Assert.That(scope.ServiceProvider.GetService(type)).IsNotNull().Because(type.Name);
        }
    }

    [Test]
    public async Task リクエストごとに_その時の店のDBとフォルダだけを読む()
    {
        using var a = new Fixture();
        using var b = new Fixture();
        // 同じ slug の商品と、同じ形の注文を 2 つの店に作る
        a.Products.Create("same", "店 A の商品", "100", null);
        b.Products.Create("same", "店 B の商品", "200", null);
        await a.Products.SaveFile("same", "a.zip", new MemoryStream("a"u8.ToArray()), default);
        await b.Products.SaveFile("same", "b.zip", new MemoryStream("b"u8.ToArray()), default);
        var orderA = a.Orders.Create(NewOrder(a, "same"));
        var orderB = b.Orders.Create(NewOrder(b, "same"));
        a.Settings.Save(k => k == "name" ? "店 A" : null);
        b.Settings.Save(k => k == "name" ? "店 B" : null);

        var shopA = new ShopContext("a", a.Db, Path.Combine(a.Dir, "products"));
        var shopB = new ShopContext("b", b.Db, Path.Combine(b.Dir, "products"));
        using var sp = Build(Services(new SingleShop(a.Db, Path.Combine(a.Dir, "products"))));

        using (var scope = Scope(sp, shopA))
        {
            var s = scope.ServiceProvider;
            await Assert.That(s.GetRequiredService<Products>().Get("same")!.Name).IsEqualTo("店 A の商品");
            await Assert.That(Join.Of(s.GetRequiredService<Products>().Get("same")!.Files)).IsEqualTo("a.zip");
            await Assert.That(s.GetRequiredService<Settings>().Shop().Name).IsEqualTo("店 A");
            await Assert.That(s.GetRequiredService<Orders>().ByToken(orderA.Token)?.Id).IsEqualTo(orderA.Id);
            // 店 B の注文のトークンは、店 A では見つからない
            await Assert.That(s.GetRequiredService<Orders>().ByToken(orderB.Token)).IsNull();
            await Assert.That(s.GetRequiredService<Orders>().ByCode(orderB.Code)).IsNull();
        }

        using (var scope = Scope(sp, shopB))
        {
            var s = scope.ServiceProvider;
            await Assert.That(s.GetRequiredService<Products>().Get("same")!.Name).IsEqualTo("店 B の商品");
            await Assert.That(Join.Of(s.GetRequiredService<Products>().Get("same")!.Files)).IsEqualTo("b.zip");
            await Assert.That(s.GetRequiredService<Settings>().Shop().Name).IsEqualTo("店 B");
            await Assert.That(s.GetRequiredService<Orders>().ByToken(orderA.Token)).IsNull();
            // 店 B に書いても、店 A は変わらない
            s.GetRequiredService<Products>().Delete("same");
        }
        await Assert.That(a.Products.Get("same")?.Name).IsEqualTo("店 A の商品");
        await Assert.That(b.Products.Get("same")).IsNull();
    }

    static Orders.NewOrder NewOrder(Fixture f, string slug)
    {
        var p = f.Products.Get(slug)!;
        return new Orders.NewOrder
        {
            Channel = Channel.Online,
            Method = "card",
            Status = Status.Paid,
            Email = "same@example.test",
            Items = [new Orders.NewItem(p.Slug, p.Name, p.Kind, null, null, p.Price, 1)],
        };
    }

    [Test]
    public async Task Dataの外ではDbを作らない()
    {
        // 店の DB を開くのは Data/ の中 (ShopContext と resolver) だけにする。画面やサービスが勝手に別の DB を開くと、店の境目を越える道になる
        var src = Path.GetFullPath(Path.Combine(Here(), "..", "..", "src", "Noren"));
        var data = Path.Combine(src, "Data") + Path.DirectorySeparatorChar;
        var offenders = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(p => p.EndsWith(".cs", StringComparison.Ordinal) || p.EndsWith(".cshtml", StringComparison.Ordinal))
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(p => !p.StartsWith(data, StringComparison.Ordinal))
            .Where(p => File.ReadAllText(p) is var text && (text.Contains("new Db(", StringComparison.Ordinal) || text.Contains("Db.FromEnvironment", StringComparison.Ordinal)))
            .Select(p => Path.GetRelativePath(src, p))
            .ToList();
        await Assert.That(Directory.Exists(data)).IsTrue();
        await Assert.That(Join.Of(offenders)).IsEqualTo("");
    }

    /// <summary>Host 以外で店を開いてよい型 (src/Noren からの相対パス)。足すときは、渡す shopId が control の行から来ることを確かめてから</summary>
    static readonly string[] BackgroundCallers = [Path.Combine("Data", "ShopImport.cs"), Path.Combine("Services", "ApiHost.cs"), Path.Combine("Services", "PlatformHost.cs")];

    [Test]
    public async Task ForBackgroundを呼ぶのは一覧の型だけ()
    {
        var src = Path.GetFullPath(Path.Combine(Here(), "..", "..", "src", "Noren"));
        string[] definitions = [Path.Combine("Data", "ShopContext.cs"), Path.Combine("Data", "Shops.cs")];
        var callers = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(p => p.EndsWith(".cs", StringComparison.Ordinal) || p.EndsWith(".cshtml", StringComparison.Ordinal))
            .Select(p => Path.GetRelativePath(src, p))
            .Where(p => !p.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !p.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Where(p => !definitions.Contains(p) && File.ReadAllText(Path.Combine(src, p)).Contains("ForBackground", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        await Assert.That(Join.Of(callers)).IsEqualTo(Join.Of(BackgroundCallers));
    }

    static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}

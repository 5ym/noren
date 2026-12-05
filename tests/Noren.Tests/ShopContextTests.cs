using System.Runtime.CompilerServices;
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

    /// <summary>店をテストの中で切り替えられる resolver (SaaS で Host ごとに店が変わるのと同じ形)。</summary>
    sealed class SwitchShop(ShopContext first) : IShopResolver
    {
        public ShopContext Shop { get; set; } = first;
        public ShopContext Current() => Shop;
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
    public async Task SingleShopはいつも同じ店を返し_リクエストごとにDbを作らない()
    {
        using var f = new Fixture();
        using var sp = Build(Services(new SingleShop(f.Db, Path.Combine(f.Dir, "products"))));
        using var a = sp.CreateScope();
        using var b = sp.CreateScope();
        var first = a.ServiceProvider.GetRequiredService<ShopContext>();
        await Assert.That(b.ServiceProvider.GetRequiredService<ShopContext>()).IsSameReferenceAs(first);
        await Assert.That(first.Db).IsSameReferenceAs(f.Db);
    }

    [Test]
    public async Task singletonが店のデータを掴んでいない()
    {
        // ValidateOnBuild と ValidateScopes は、singleton が scoped を受け取る登録があると Build で落ちる
        using var f = new Fixture();
        using var sp = Build(Services(new SingleShop(f.Db, Path.Combine(f.Dir, "products"))));
        // 外 (root) から店のデータを取ろうとすると断られる。リクエストの外で店のデータに触る道が無い
        await Assert.That(() => sp.GetRequiredService<Orders>()).Throws<InvalidOperationException>();
        using var scope = sp.CreateScope();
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
        var resolver = new SwitchShop(shopA);
        using var sp = Build(Services(resolver));

        using (var scope = sp.CreateScope())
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

        resolver.Shop = shopB;
        using (var scope = sp.CreateScope())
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
            .Where(p => p.EndsWith(".cs", StringComparison.Ordinal) || p.EndsWith(".razor", StringComparison.Ordinal))
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(p => !p.StartsWith(data, StringComparison.Ordinal))
            .Where(p => File.ReadAllText(p) is var text && (text.Contains("new Db(", StringComparison.Ordinal) || text.Contains("Db.FromEnvironment", StringComparison.Ordinal)))
            .Select(p => Path.GetRelativePath(src, p))
            .ToList();
        await Assert.That(Directory.Exists(data)).IsTrue();
        await Assert.That(Join.Of(offenders)).IsEqualTo("");
    }

    static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}

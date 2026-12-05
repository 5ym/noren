using Microsoft.Extensions.Logging.Abstractions;
using Noren.Data;
using Noren.Domain;
using Noren.Services;

namespace Noren.Tests;

/// <summary>saas の店ごとの上限 (docs/saas.md の「PR 17c」)</summary>
public class LimitsTests
{
    static Func<string, string?> Env(params (string Key, string Value)[] values) =>
        name => values.FirstOrDefault(v => v.Key == name).Value ?? name switch
        {
            "NOREN_MODE" => "saas",
            "SAAS_BASE_DOMAIN" => "shop.test",
            _ => SaasTests.MailEnv(name),
        };

    [Test]
    public async Task 上限の設定は既定があり_正の整数でなければ起動しない()
    {
        var d = SaasConfig.From(Env())!;
        await Assert.That(d.FreeBuyersPerMonth).IsEqualTo(1000);
        await Assert.That(d.StorageBytes).IsEqualTo(1024L * 1024 * 1024);
        var set = SaasConfig.From(Env(("SHOP_FREE_BUYERS_PER_MONTH", "3"), ("SHOP_STORAGE_MB", "5")))!;
        await Assert.That(set.FreeBuyersPerMonth).IsEqualTo(3);
        await Assert.That(set.StorageBytes).IsEqualTo(5L * 1024 * 1024);
        foreach (var bad in new[] { "0", "-1", "1.5", " 1", "x", "" })
        {
            await Assert.That(() => SaasConfig.From(Env(("SHOP_STORAGE_MB", bad)))).Throws<InvalidOperationException>().Because(bad);
            await Assert.That(() => SaasConfig.From(Env(("SHOP_FREE_BUYERS_PER_MONTH", bad)))).Throws<InvalidOperationException>().Because(bad);
        }
    }

    [Test]
    public async Task 月の始まりは日本時間()
    {
        // 2026-11-30T15:00Z は日本時間の 12-01 0:00
        var start = DateTimeOffset.Parse("2026-11-30T15:00:00Z").ToUnixTimeMilliseconds();
        await Assert.That(ShopLimits.MonthStart(start)).IsEqualTo(start);
        await Assert.That(ShopLimits.MonthStart(start - 1)).IsEqualTo(DateTimeOffset.Parse("2026-10-31T15:00:00Z").ToUnixTimeMilliseconds());
        await Assert.That(ShopLimits.MonthStart(start + 86_400_000L * 10)).IsEqualTo(start);
    }

    static Products Limited(Fixture f, long max) => new(f.Db, Path.Combine(f.Dir, "products")) { MaxBytes = max };

    static MemoryStream Bytes(int n) => new(new byte[n].Select(_ => (byte)1).ToArray());

    [Test]
    public async Task ファイルは大きさが要り_合計が上限を超えるなら何も書かない()
    {
        using var f = new Fixture();
        f.Products.Create("dl", "品", "500", null);
        var p = Limited(f, 100);
        // 大きさが分からない (Content-Length が無い)
        var e = await Assert.That(() => p.SaveFile("dl", "a.zip", Bytes(10), default)).Throws<ProductException>();
        await Assert.That(e!.Status).IsEqualTo(411);
        await p.SaveFile("dl", "a.zip", Bytes(60), default, 60);
        e = await Assert.That(() => p.SaveFile("dl", "b.zip", Bytes(50), default, 50)).Throws<ProductException>();
        await Assert.That(e!.Status).IsEqualTo(413);
        await Assert.That(File.Exists(p.FilePath("dl", "b.zip"))).IsFalse();
        await Assert.That(File.Exists(p.FilePath("dl", "b.zip.uploading"))).IsFalse();
        // 同じ名前の置き換えは古いものを引いて数える
        await p.SaveFile("dl", "a.zip", Bytes(90), default, 90);
        await Assert.That(p.UsedBytes()).IsEqualTo(90L);
        // 画像も合計に入る
        e = await Assert.That(() => p.SaveImage("dl", "image/png", 20, Bytes(20), default)).Throws<ProductException>();
        await Assert.That(e!.Status).IsEqualTo(413);
        await p.SaveImage("dl", "image/png", 10, Bytes(10), default);
        await Assert.That(p.UsedBytes()).IsEqualTo(100L);
        // 上限の無い single は大きさが無くても受ける
        await f.Products.SaveFile("dl", "c.zip", Bytes(500), default);
    }

    static Orders.NewOrder Free(string email, string channel = Channel.Online, string method = "free") => new()
    {
        Channel = channel,
        Method = method,
        Status = Status.Paid,
        Email = email,
        Items = [new Orders.NewItem("p", "品", Kind.Goods, null, null, 0, 1)],
    };

    [Test]
    public async Task 手数料の無い注文はアドレスを数え_数えたアドレスは続けて受ける()
    {
        using var f = new Fixture();
        var since = Clock.Now() - 1000;
        f.Orders.Create(Free("a@example.test"));
        f.Orders.Create(Free("B@example.test", method: "cash"));
        // カードの注文と会場の販売は数えない
        f.Orders.Create(Free("card@example.test", method: "card"));
        f.Orders.Create(Free("counter@example.test", channel: Channel.Counter, method: "cash"));
        await Assert.That(f.Orders.FreeBuyers(since)).IsEqualTo(2L);
        await Assert.That(f.Orders.FreeBuyerAllowed("c@example.test", since, 2)).IsFalse();
        await Assert.That(f.Orders.FreeBuyerAllowed("b@example.test", since, 2)).IsTrue();
        await Assert.That(f.Orders.FreeBuyerAllowed("c@example.test", since, 3)).IsTrue();
        // 次の月は数え直す
        await Assert.That(f.Orders.FreeBuyerAllowed("c@example.test", Clock.Now() + 1000, 2)).IsTrue();
    }

    [Test]
    public async Task 上限に達したら新しいアドレスの申し込みを断る()
    {
        using var f = new Fixture();
        f.Products.Create("free", "無料の品", "0", Kind.Goods);
        var product = f.Products.Get("free")!;
        var checkout = new Checkout(f.Orders, new ShopStripe(null, saas: false, feeBp: 0), f.Settings, new Deliverer(f.Settings, f.Products, new Outbox()),
            new Notifier(new NoHttp(), NullLogger<Notifier>.Instance), NullLogger<Checkout>.Instance, new ShopLimits(1, null));
        List<Orders.NewItem> items = [new("free", "無料の品", Kind.Goods, null, null, 0, 1)];
        await checkout.Reserve(product, items, ("a@example.test", "A"), "https://a.shop.test");
        await Assert.That(() => checkout.Reserve(product, items, ("b@example.test", "B"), "https://a.shop.test")).Throws<SelectionException>();
        await checkout.Reserve(product, items, ("A@example.test", "A"), "https://a.shop.test");
        await Assert.That(f.Orders.List().Count).IsEqualTo(2);
    }
}

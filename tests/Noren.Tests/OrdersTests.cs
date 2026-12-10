using Noren.Data;
using Noren.Domain;

namespace Noren.Tests;

/// <summary>注文の作り方と、会場での受け渡し。Webhook・メールは別のテスト。</summary>
public class OrdersTests
{
    static Func<string, string?> Form(Dictionary<string, string>? fields = null) =>
        k => fields?.GetValueOrDefault(k);

    /// <summary>SvelteKit のアプリの orders.test と同じ商品をそろえる。</summary>
    static async Task<Fixture> Shop()
    {
        var f = new Fixture();
        f.Products.Create("o-dl", "資料", "800", null);
        await f.Products.SaveFile("o-dl", "guide.pdf", new MemoryStream("pdf bytes"u8.ToArray()), default);
        f.Products.Create("o-shirt", "シャツ", "2000", Kind.Goods);
        f.Products.AddVariants("o-shirt", "S\nM");
        f.Products.Create("o-pin", "バッジ", "300", Kind.Goods);
        f.Products.Create("o-ticket", "入場券", "1000", Kind.Ticket);
        using (var c = f.Db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE product SET payOnSite = 1 WHERE slug IN ('o-shirt', 'o-ticket')";
            cmd.ExecuteNonQuery();
        }
        return f;
    }

    [Test]
    public async Task ダウンロード商品は1点_種類の無い物販はqty_種類ごとはqty_id()
    {
        using var f = await Shop();
        var view = f.Products.Get;
        var dl = Selection.FromProductForm(Form(new() { ["qty"] = "5" }), view("o-dl")!);
        await Assert.That(dl.Count).IsEqualTo(1);
        await Assert.That(dl[0]).IsEqualTo(new Orders.NewItem("o-dl", "資料", Kind.Download, null, null, 800, 1));
        await Assert.That(Selection.FromProductForm(Form(), view("o-pin")!)[0].Count).IsEqualTo(1);
        var pin = Selection.FromProductForm(Form(new() { ["qty"] = "3" }), view("o-pin")!);
        await Assert.That(pin[0].Count).IsEqualTo(3);
        await Assert.That(pin[0].VariantId).IsNull();
        var s = view("o-shirt")!.Variants[0];
        var m = view("o-shirt")!.Variants[1];
        var shirt = Selection.FromProductForm(Form(new() { [$"qty-{s.Id}"] = "0", [$"qty-{m.Id}"] = "2" }), view("o-shirt")!);
        await Assert.That(shirt.Count).IsEqualTo(1);
        await Assert.That(shirt[0].VariantId).IsEqualTo(m.Id);
        await Assert.That(shirt[0].VariantName).IsEqualTo("M");
        await Assert.That(shirt[0].Count).IsEqualTo(2);
        foreach (var bad in new Dictionary<string, string>[]
                 {
                     new(), new() { [$"qty-{s.Id}"] = "-1" }, new() { [$"qty-{s.Id}"] = "1.5" }, new() { [$"qty-{s.Id}"] = "100" },
                 })
        {
            await Assert.That(() => Selection.FromProductForm(Form(bad), view("o-shirt")!)).Throws<SelectionException>();
        }
    }

    [Test]
    public async Task 当日販売はまとめて読み_ダウンロード商品は売らない()
    {
        using var f = await Shop();
        var s = f.Products.Get("o-shirt")!.Variants[0];
        var items = Selection.FromCounterForm(
            Form(new() { [$"q:o-shirt:{s.Id}"] = "2", ["q:o-pin"] = "1", ["q:o-dl"] = "1" }),
            [f.Products.Get("o-shirt")!, f.Products.Get("o-pin")!, f.Products.Get("o-dl")!]);
        await Assert.That(Join.Of(items.Select(i => $"{i.ProductSlug}:{i.Count}"))).IsEqualTo("o-shirt:2,o-pin:1");
        await Assert.That(() => Selection.FromCounterForm(Form(), [f.Products.Get("o-pin")!]))
            .Throws<SelectionException>().WithMessageContaining("1 つ以上");
    }

    [Test]
    public async Task 予約の連絡先はメールと名前が要る()
    {
        await Assert.That(Selection.Contact(Form(new() { ["email"] = "a@b.cd", ["name"] = " 山田 " }))).IsEqualTo(("a@b.cd", "山田"));
        await Assert.That(() => Selection.Contact(Form(new() { ["email"] = "nope", ["name"] = "x" }))).Throws<SelectionException>();
        await Assert.That(() => Selection.Contact(Form(new() { ["email"] = "a@b.cd", ["name"] = "" }))).Throws<SelectionException>();
    }

    [Test]
    public async Task QRの番号は読み違えやすい文字を含まない12文字_URLからも取り出せる()
    {
        for (var i = 0; i < 200; i++) await Assert.That(OrderCode.IsCode(Rand.Code())).IsTrue();
        var code = Rand.Code();
        await Assert.That(OrderCode.FromScan(code)).IsEqualTo(code);
        await Assert.That(OrderCode.FromScan($" {code}\n")).IsEqualTo(code);
        await Assert.That(OrderCode.FromScan($"https://other.example/staff/o/{code}")).IsEqualTo(code);
        await Assert.That(OrderCode.FromScan($"https://x.example/orders/{code}")).IsNull();
        await Assert.That(OrderCode.FromScan("O0O0O0O0O0O0")).IsNull();
        await Assert.That(OrderCode.FromScan("hello")).IsNull();
        // 注文ページの鍵は 32 バイトの base64url
        await Assert.That(Rand.Token().Length).IsEqualTo(43);
    }

    [Test]
    public async Task 支払い済みは1回だけ渡せる_取り消すと戻る()
    {
        using var f = await Shop();
        var o = f.Orders.Create(new()
        {
            Channel = Channel.Online,
            Method = "card",
            Status = Status.Paid,
            Email = "a@example.test",
            Items = Selection.FromProductForm(Form(), f.Products.Get("o-pin")!),
        });
        await Assert.That(o.NeedsHanding).IsTrue();
        await Assert.That(o.HandWord).IsEqualTo("受け取り");
        await Assert.That(o.PaidAt).IsNotNull();
        await Assert.That(f.Orders.AwaitingHand(Kind.Goods).Any(x => x.Id == o.Id)).IsTrue();
        await Assert.That(f.Orders.Hand(o.Id, "スタッフ A", collect: true)).IsFalse(); // 当日払いではない
        await Assert.That(f.Orders.Hand(o.Id, "スタッフ A")).IsTrue();
        await Assert.That(f.Orders.Hand(o.Id, "スタッフ B")).IsFalse();
        await Assert.That(f.Orders.ById(o.Id)!.HandedBy).IsEqualTo("スタッフ A");
        await Assert.That(f.Orders.AwaitingHand(Kind.Goods).Any(x => x.Id == o.Id)).IsFalse();
        await Assert.That(f.Orders.RecentlyHanded(Kind.Goods).Any(x => x.Id == o.Id)).IsTrue();
        await Assert.That(f.Orders.Unhand(o.Id)).IsTrue();
        await Assert.That(f.Orders.Unhand(o.Id)).IsFalse();
        await Assert.That(f.Orders.ById(o.Id)!.HandedAt).IsNull();
    }

    [Test]
    public async Task 当日払いの未払いは_代金を受けたときに支払い済み_入場済みになる()
    {
        using var f = await Shop();
        var o = f.Orders.Create(new()
        {
            Channel = Channel.Online,
            Method = "cash",
            Status = Status.Unpaid,
            Email = "b@example.test",
            Items = Selection.FromProductForm(Form(new() { ["qty"] = "2" }), f.Products.Get("o-ticket")!),
        });
        await Assert.That(o.HandWord).IsEqualTo("入場");
        await Assert.That(o.Amount).IsEqualTo(2000);
        await Assert.That(f.Orders.Hand(o.Id, "受付")).IsFalse();
        await Assert.That(f.Orders.Hand(o.Id, "受付", collect: true)).IsTrue();
        var after = f.Orders.ById(o.Id)!;
        await Assert.That(after.Status).IsEqualTo(Status.Paid);
        await Assert.That(after.HandedBy).IsEqualTo("受付");
        await Assert.That(after.PaidAt).IsNotNull();
    }

    [Test]
    public async Task Squareの当日販売は会計待ちから_戻ってきたときに済む()
    {
        using var f = await Shop();
        var o = f.Orders.Create(new()
        {
            Channel = Channel.Counter,
            Method = "square",
            Status = Status.Pending,
            Items = Selection.FromProductForm(Form(), f.Products.Get("o-pin")!),
        });
        // 店の入金待ち (オンライン) には数えない
        var before = f.Orders.CountPending();
        await Assert.That(f.Orders.SettleSquare(o.Id, "レジ")).IsTrue();
        await Assert.That(f.Orders.SettleSquare(o.Id, "レジ")).IsFalse();
        var after = f.Orders.ById(o.Id)!;
        await Assert.That(after.Status).IsEqualTo(Status.Paid);
        await Assert.That(after.HandedBy).IsEqualTo("レジ");
        await Assert.That(f.Orders.CountPending()).IsEqualTo(before);
    }

    [Test]
    public async Task Squareの戻りは1回きりの値が合うときだけ済む()
    {
        using var f = await Shop();
        Orders.NewOrder Square(string? nonce) => new()
        {
            Channel = Channel.Counter,
            Method = "square",
            Status = Status.Pending,
            Items = Selection.FromProductForm(Form(), f.Products.Get("o-pin")!),
            SquareNonce = nonce,
        };
        var o = f.Orders.Create(Square("right"));
        // 値は DB にハッシュだけ
        using (var c = f.Db.Open())
            await Assert.That(c.ExecuteScalar<string>("SELECT squareNonce FROM purchase WHERE id = @id", Sql.Args(new { id = o.Id }))).IsNotEqualTo("right");
        foreach (var metadata in new[] { null, "", o.Code, $"{o.Code}.", $"{o.Code}.wrong", ".right", "bad.right" })
            await Assert.That(f.Orders.SquareReturn(metadata, "レジ")).IsNull().Because(metadata ?? "null");
        await Assert.That(f.Orders.ById(o.Id)!.Status).IsEqualTo(Status.Pending);

        var settled = f.Orders.SquareReturn($"{o.Code}.right", "レジ");
        await Assert.That(settled!.Status).IsEqualTo(Status.Paid);
        await Assert.That(settled.HandedBy).IsEqualTo("レジ");
        // 再読み込みは済んだと出すだけ
        await Assert.That(f.Orders.SquareReturn($"{o.Code}.right", "別の人")!.HandedBy).IsEqualTo("レジ");

        // 取り消し・期限切れになった注文は、値が合っても済まず、渡してよいとも出さない
        var expired = f.Orders.Create(Square("late"));
        f.Orders.MarkUnpaid(expired.Id, Status.Expired);
        await Assert.That(f.Orders.SquareReturn($"{expired.Code}.late", "レジ")).IsNull();
        await Assert.That(f.Orders.ById(expired.Id)!.Status).IsEqualTo(Status.Expired);

        // 値の無い (上げる前の) 会計待ちは戻りで済まない
        var old = f.Orders.Create(Square(null));
        await Assert.That(f.Orders.SquareReturn($"{old.Code}.x", "レジ")).IsNull();
    }

    [Test]
    public async Task 決済の結果は支払い済みを入金待ちに戻さない()
    {
        using var f = await Shop();
        var o = f.Orders.Create(new()
        {
            Channel = Channel.Online,
            Method = "stripe",
            Status = Status.Open,
            Items = Selection.FromProductForm(Form(), f.Products.Get("o-dl")!),
        });
        f.Orders.AttachSession(o.Id, "cs_test_1");
        await Assert.That(f.Orders.BySession("cs_test_1")!.Id).IsEqualTo(o.Id);
        // 決済画面を開いただけの注文は一覧に出さない
        await Assert.That(f.Orders.List().Any(x => x.Id == o.Id)).IsFalse();
        f.Orders.CompleteCheckout(o.Id, "c@example.test", null, "konbini", Status.Pending, 123);
        await Assert.That(f.Orders.CountPending()).IsEqualTo(1);
        await Assert.That(f.Orders.List()[0].Id).IsEqualTo(o.Id);
        f.Orders.CompleteCheckout(o.Id, "c@example.test", null, null, Status.Paid);
        var paid = f.Orders.ById(o.Id)!;
        await Assert.That(paid.Status).IsEqualTo(Status.Paid);
        await Assert.That(paid.Method).IsEqualTo("konbini");
        await Assert.That(paid.ExpiresAt).IsEqualTo(123);
        await Assert.That(paid.PaidAt).IsNotNull();
        f.Orders.CompleteCheckout(o.Id, "c@example.test", null, null, Status.Pending);
        await Assert.That(f.Orders.ById(o.Id)!.Status).IsEqualTo(Status.Paid);
        await Assert.That(f.Orders.MarkUnpaid(o.Id, Status.Failed)).IsFalse();

        await Assert.That(f.Orders.ClaimMail(o.Id)).IsTrue();
        await Assert.That(f.Orders.ClaimMail(o.Id)).IsFalse();
        f.Orders.ReleaseMail(o.Id);
        await Assert.That(f.Orders.ClaimMail(o.Id)).IsTrue();
    }

    [Test]
    public async Task 同じアドレスの予約を数える_大文字小文字は区別しない()
    {
        using var f = await Shop();
        for (var i = 0; i < 3; i++)
        {
            f.Orders.Create(new()
            {
                Channel = Channel.Online,
                Method = "cash",
                Status = Status.Unpaid,
                Email = "R@example.test",
                Items = Selection.FromProductForm(Form(), f.Products.Get("o-pin")!),
            });
        }
        await Assert.That(f.Orders.RecentReservations("r@EXAMPLE.test", 3_600_000)).IsEqualTo(3);
        await Assert.That(() => f.Orders.Create(new() { Channel = Channel.Online, Method = "cash", Status = Status.Unpaid, Items = [] }))
            .Throws<InvalidOperationException>();
    }
}

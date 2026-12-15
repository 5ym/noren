using Noren.Data;
using Noren.Domain;

namespace Noren.Tests;

/// <summary>注文の作り方と、会場での受け渡し。Webhook・メールは別のテスト。</summary>
[TestClass]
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

    [TestMethod]
    public async Task ダウンロード商品は1点_種類の無い物販はqty_種類ごとはqty_id()
    {
        using var f = await Shop();
        var view = f.Products.Get;
        var dl = Selection.FromProductForm(Form(new() { ["qty"] = "5" }), view("o-dl")!);
        Assert.AreEqual(1, dl.Count);
        Assert.AreEqual(new Orders.NewItem("o-dl", "資料", Kind.Download, null, null, 800, 1), dl[0]);
        Assert.AreEqual(1, Selection.FromProductForm(Form(), view("o-pin")!)[0].Count);
        var pin = Selection.FromProductForm(Form(new() { ["qty"] = "3" }), view("o-pin")!);
        Assert.AreEqual(3, pin[0].Count);
        Assert.IsNull(pin[0].VariantId);
        var s = view("o-shirt")!.Variants[0];
        var m = view("o-shirt")!.Variants[1];
        var shirt = Selection.FromProductForm(Form(new() { [$"qty-{s.Id}"] = "0", [$"qty-{m.Id}"] = "2" }), view("o-shirt")!);
        Assert.AreEqual(1, shirt.Count);
        Assert.AreEqual(m.Id, shirt[0].VariantId);
        Assert.AreEqual("M", shirt[0].VariantName);
        Assert.AreEqual(2, shirt[0].Count);
        foreach (var bad in new Dictionary<string, string>[]
                 {
                     new(), new() { [$"qty-{s.Id}"] = "-1" }, new() { [$"qty-{s.Id}"] = "1.5" }, new() { [$"qty-{s.Id}"] = "100" },
                 })
        {
            Assert.Throws<SelectionException>(() => Selection.FromProductForm(Form(bad), view("o-shirt")!));
        }
    }

    [TestMethod]
    public async Task 当日販売はまとめて読み_ダウンロード商品は売らない()
    {
        using var f = await Shop();
        var s = f.Products.Get("o-shirt")!.Variants[0];
        var items = Selection.FromCounterForm(
            Form(new() { [$"q:o-shirt:{s.Id}"] = "2", ["q:o-pin"] = "1", ["q:o-dl"] = "1" }),
            [f.Products.Get("o-shirt")!, f.Products.Get("o-pin")!, f.Products.Get("o-dl")!]);
        Assert.AreEqual("o-shirt:2,o-pin:1", Join.Of(items.Select(i => $"{i.ProductSlug}:{i.Count}")));
        Assert.Contains("1 つ以上", Assert.Throws<SelectionException>(() => Selection.FromCounterForm(Form(), [f.Products.Get("o-pin")!])).Message);
    }

    [TestMethod]
    public void 予約の連絡先はメールと名前が要る()
    {
        Assert.AreEqual(("a@b.cd", "山田"), Selection.Contact(Form(new() { ["email"] = "a@b.cd", ["name"] = " 山田 " })));
        Assert.Throws<SelectionException>(() => Selection.Contact(Form(new() { ["email"] = "nope", ["name"] = "x" })));
        Assert.Throws<SelectionException>(() => Selection.Contact(Form(new() { ["email"] = "a@b.cd", ["name"] = "" })));
    }

    [TestMethod]
    public void QRの番号は読み違えやすい文字を含まない12文字_URLからも取り出せる()
    {
        for (var i = 0; i < 200; i++) Assert.IsTrue(OrderCode.IsCode(Rand.Code()));
        var code = Rand.Code();
        Assert.AreEqual(code, OrderCode.FromScan(code));
        Assert.AreEqual(code, OrderCode.FromScan($" {code}\n"));
        Assert.AreEqual(code, OrderCode.FromScan($"https://other.example/staff/o/{code}"));
        Assert.IsNull(OrderCode.FromScan($"https://x.example/orders/{code}"));
        Assert.IsNull(OrderCode.FromScan("O0O0O0O0O0O0"));
        Assert.IsNull(OrderCode.FromScan("hello"));
        // 注文ページの鍵は 32 バイトの base64url
        Assert.AreEqual(43, Rand.Token().Length);
    }

    [TestMethod]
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
        Assert.IsTrue(o.NeedsHanding);
        Assert.AreEqual("受け取り", o.HandWord);
        Assert.IsNotNull(o.PaidAt);
        Assert.IsTrue(f.Orders.AwaitingHand(Kind.Goods).Any(x => x.Id == o.Id));
        Assert.IsFalse(f.Orders.Hand(o.Id, "スタッフ A", collect: true)); // 当日払いではない
        Assert.IsTrue(f.Orders.Hand(o.Id, "スタッフ A"));
        Assert.IsFalse(f.Orders.Hand(o.Id, "スタッフ B"));
        Assert.AreEqual("スタッフ A", f.Orders.ById(o.Id)!.HandedBy);
        Assert.IsFalse(f.Orders.AwaitingHand(Kind.Goods).Any(x => x.Id == o.Id));
        Assert.IsTrue(f.Orders.RecentlyHanded(Kind.Goods).Any(x => x.Id == o.Id));
        Assert.IsTrue(f.Orders.Unhand(o.Id));
        Assert.IsFalse(f.Orders.Unhand(o.Id));
        Assert.IsNull(f.Orders.ById(o.Id)!.HandedAt);
    }

    [TestMethod]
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
        Assert.AreEqual("入場", o.HandWord);
        Assert.AreEqual(2000, o.Amount);
        Assert.IsFalse(f.Orders.Hand(o.Id, "受付"));
        Assert.IsTrue(f.Orders.Hand(o.Id, "受付", collect: true));
        var after = f.Orders.ById(o.Id)!;
        Assert.AreEqual(Status.Paid, after.Status);
        Assert.AreEqual("受付", after.HandedBy);
        Assert.IsNotNull(after.PaidAt);
    }

    [TestMethod]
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
        Assert.IsTrue(f.Orders.SettleSquare(o.Id, "レジ"));
        Assert.IsFalse(f.Orders.SettleSquare(o.Id, "レジ"));
        var after = f.Orders.ById(o.Id)!;
        Assert.AreEqual(Status.Paid, after.Status);
        Assert.AreEqual("レジ", after.HandedBy);
        Assert.AreEqual(before, f.Orders.CountPending());
    }

    [TestMethod]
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
            Assert.AreNotEqual("right", c.ExecuteScalar<string>("SELECT squareNonce FROM purchase WHERE id = @id", Sql.Args(new { id = o.Id })));
        foreach (var metadata in new[] { null, "", o.Code, $"{o.Code}.", $"{o.Code}.wrong", ".right", "bad.right" })
            Assert.IsNull(f.Orders.SquareReturn(metadata, "レジ"), metadata ?? "null");
        Assert.AreEqual(Status.Pending, f.Orders.ById(o.Id)!.Status);

        var settled = f.Orders.SquareReturn($"{o.Code}.right", "レジ");
        Assert.AreEqual(Status.Paid, settled!.Status);
        Assert.AreEqual("レジ", settled.HandedBy);
        // 再読み込みは済んだと出すだけ
        Assert.AreEqual("レジ", f.Orders.SquareReturn($"{o.Code}.right", "別の人")!.HandedBy);

        // 取り消し・期限切れになった注文は、値が合っても済まず、渡してよいとも出さない
        var expired = f.Orders.Create(Square("late"));
        f.Orders.MarkUnpaid(expired.Id, Status.Expired);
        Assert.IsNull(f.Orders.SquareReturn($"{expired.Code}.late", "レジ"));
        Assert.AreEqual(Status.Expired, f.Orders.ById(expired.Id)!.Status);

        // 値の無い (上げる前の) 会計待ちは戻りで済まない
        var old = f.Orders.Create(Square(null));
        Assert.IsNull(f.Orders.SquareReturn($"{old.Code}.x", "レジ"));
    }

    [TestMethod]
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
        Assert.AreEqual(o.Id, f.Orders.BySession("cs_test_1")!.Id);
        // 決済画面を開いただけの注文は一覧に出さない
        Assert.IsFalse(f.Orders.List().Any(x => x.Id == o.Id));
        f.Orders.CompleteCheckout(o.Id, "c@example.test", null, "konbini", Status.Pending, 123);
        Assert.AreEqual(1, f.Orders.CountPending());
        Assert.AreEqual(o.Id, f.Orders.List()[0].Id);
        f.Orders.CompleteCheckout(o.Id, "c@example.test", null, null, Status.Paid);
        var paid = f.Orders.ById(o.Id)!;
        Assert.AreEqual(Status.Paid, paid.Status);
        Assert.AreEqual("konbini", paid.Method);
        Assert.AreEqual(123, paid.ExpiresAt);
        Assert.IsNotNull(paid.PaidAt);
        f.Orders.CompleteCheckout(o.Id, "c@example.test", null, null, Status.Pending);
        Assert.AreEqual(Status.Paid, f.Orders.ById(o.Id)!.Status);
        Assert.IsFalse(f.Orders.MarkUnpaid(o.Id, Status.Failed));

        Assert.IsTrue(f.Orders.ClaimMail(o.Id));
        Assert.IsFalse(f.Orders.ClaimMail(o.Id));
        f.Orders.ReleaseMail(o.Id);
        Assert.IsTrue(f.Orders.ClaimMail(o.Id));
    }

    [TestMethod]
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
        Assert.AreEqual(3, f.Orders.RecentReservations("r@EXAMPLE.test", 3_600_000));
        Assert.Throws<InvalidOperationException>(() => f.Orders.Create(new() { Channel = Channel.Online, Method = "cash", Status = Status.Unpaid, Items = [] }));
    }
}

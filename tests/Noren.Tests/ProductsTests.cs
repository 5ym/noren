using Noren.Data;
using Noren.Domain;

namespace Noren.Tests;

[TestClass]
public class ProductsTests
{
    public TestContext TestContext { get; set; } = null!;

    static readonly Products.Update Blank = new("x", "1", "", "", false, false, true, "0");

    [TestMethod]
    [DoNotParallelize]
    public void 最初の起動で種類ごとの見本が入る_二度目は入れない()
    {
        using var f = new Fixture();
        f.Products.SeedIfEmpty();
        var all = f.Products.List(all: true);
        Assert.AreEqual("sample-guide:download,sample-tshirt:goods,sample-ticket:ticket", Join.Of(all.Select(p => $"{p.Slug}:{p.Kind}")));
        // ダウンロードの見本はファイル付きで買える。T シャツはサイズを持つ
        Assert.IsTrue(all[0].Available);
        Assert.AreEqual("sample.txt", Join.Of(all[0].Files));
        Assert.AreEqual("S,M,L,XL", Join.Of(all[1].Variants.Select(v => v.Name)));
        Assert.IsTrue(all[1].Product.PayOnSite);
        f.Products.SeedIfEmpty();
        Assert.AreEqual(3, f.Products.List(all: true).Count);
    }

    [TestMethod]
    [DoNotParallelize]
    public void SAMPLE_PRODUCTSがfalseなら見本を入れない()
    {
        using var f = new Fixture();
        Environment.SetEnvironmentVariable("SAMPLE_PRODUCTS", "false");
        try
        {
            f.Products.SeedIfEmpty();
            Assert.AreEqual(0, f.Products.List(all: true).Count);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SAMPLE_PRODUCTS", null);
        }
    }

    [TestMethod]
    public async Task 入口の検証()
    {
        using var f = new Fixture();
        Assert.Throws<ProductException>(() => f.Products.Create("Bad Slug", "x", "1", null));
        Assert.Throws<ProductException>(() => f.Products.Create("ok", "", "1", null));
        Assert.Throws<ProductException>(() => f.Products.Create("ok", "x", "-1", null));
        Assert.Throws<ProductException>(() => f.Products.Create("ok", "x", "1.5", null));
        Assert.Contains("種類", Assert.Throws<ProductException>(() => f.Products.Create("ok", "x", "1", "food")).Message);
        var p = await f.ReadyProduct("crud", "CRUD");
        Assert.IsTrue(p.Available);
        Assert.Contains("もうあります", Assert.Throws<ProductException>(() => f.Products.Create("crud", "x", "1", null)).Message);
        // 説明の CRLF は LF に寄せる (平文の説明)。当日払いはダウンロード商品には付かない
        f.Products.Save("crud", new("CRUD 2", "700", "1000", "説明\r\n2 行目", WindowsOnly: true, PayOnSite: true, Active: false, SortOrder: "9"));
        var after = f.Products.Get("crud")!;
        Assert.AreEqual("説明\n2 行目", after.Product.Description);
        Assert.AreEqual("<p>説明<br>2 行目</p>", after.DescriptionHtml);
        Assert.IsTrue(after.Product.WindowsOnly);
        Assert.IsFalse(after.Product.PayOnSite);
        Assert.IsFalse(after.Active);
        Assert.IsFalse(after.Available);
        Assert.AreEqual(1000, after.Product.ListPrice);
        Assert.AreEqual(30, after.Off);
        f.Products.Delete("crud");
        Assert.IsNull(f.Products.Get("crud"));
    }

    [TestMethod]
    public async Task 物販_種類を足す_名前を変える_並べ替える_消す()
    {
        using var f = new Fixture();
        f.Products.Create("shirt", "シャツ", "2000", Kind.Goods);
        Assert.IsTrue(f.Products.Get("shirt")!.Available);
        f.Products.Save("shirt", Blank with { Name = "シャツ", Price = "2000", WindowsOnly = true, PayOnSite = true });
        Assert.IsFalse(f.Products.Get("shirt")!.Product.WindowsOnly);
        Assert.IsTrue(f.Products.Get("shirt")!.Product.PayOnSite);

        f.Products.AddVariants("shirt", "S\nM\r\nL、XL");
        string Names() => Join.Of(f.Products.Get("shirt")!.Variants.Select(v => v.Name));
        Assert.AreEqual("S,M,L,XL", Names());
        var vs = f.Products.Get("shirt")!.Variants;
        var s = vs[0].Id.ToString();
        var m = vs[1].Id.ToString();
        f.Products.MoveVariant("shirt", m, -1);
        Assert.AreEqual("M,S,L,XL", Names());
        // 端では何もしない
        f.Products.MoveVariant("shirt", m, -1);
        Assert.AreEqual("M,S,L,XL", Names());
        f.Products.RenameVariant("shirt", s, "SS");
        f.Products.RemoveVariant("shirt", m);
        Assert.AreEqual("SS,L,XL", Names());
        Assert.Throws<ProductException>(() => f.Products.RenameVariant("shirt", "99999", "x"));
        Assert.Throws<ProductException>(() => f.Products.AddVariants("shirt", "  "));
        Assert.Throws<ProductException>(() => f.Products.AddVariants("shirt", new string('a', 41)));
        // ダウンロード商品に種類は付かない・物販にファイルは送れない
        f.Products.Create("dl-x", "DL", "100", null);
        Assert.Contains("ダウンロード", Assert.Throws<ProductException>(() => f.Products.AddVariants("dl-x", "A")).Message);
        await Assert.ThrowsAsync<ProductException>(async () => await f.Products.SaveFile("shirt", "a.zip", new MemoryStream([1]), TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ファイル名はフォルダの中に収まるものだけ()
    {
        Assert.AreEqual("a b.zip", Products.SafeFileName("C:\\Users\\x\\a b.zip"));
        Assert.AreEqual("passwd", Products.SafeFileName("../etc/passwd"));
        Assert.Throws<ProductException>(() => Products.SafeFileName(".."));
        Assert.Throws<ProductException>(() => Products.SafeFileName(".hidden"));
        Assert.Throws<ProductException>(() => Products.SafeFileName("x.uploading"));

        using var f = new Fixture();
        await f.ReadyProduct("names");
        Assert.Contains("空", (await Assert.ThrowsAsync<ProductException>(async () => await f.Products.SaveFile("names", "empty.zip", new MemoryStream(), TestContext.CancellationToken))).Message);
        var data = new byte[1_000_004];
        data[0] = 1;
        data[1] = 2;
        data[2] = 3;
        data[^1] = 9;
        await f.Products.SaveFile("names", "stream.bin", new MemoryStream(data), TestContext.CancellationToken);
        var written = await File.ReadAllBytesAsync(f.Products.FilePath("names", "stream.bin"));
        Assert.AreEqual(1_000_004, written.Length);
        Assert.AreEqual((byte)9, written[^1]);
        Assert.IsFalse(File.Exists(f.Products.FilePath("names", "stream.bin") + ".uploading"));
        Assert.AreEqual("data.zip,stream.bin", Join.Of(f.Products.Get("names")!.Files));
        await Assert.ThrowsAsync<ProductException>(async () => await f.Products.SaveFile("nope", "a.zip", new MemoryStream([1]), TestContext.CancellationToken));
    }
}

[TestClass]
public class ImagesTests
{
    public TestContext TestContext { get; set; } = null!;

    static MemoryStream Png() => new([137, 80, 78, 71, 1, 2, 3]);

    [TestMethod]
    public async Task 足した順に並び_1枚目が代表_動かす外すで番号が付け直される()
    {
        using var f = new Fixture();
        f.Products.Create("img", "画像", "100", null);
        Assert.IsNull(f.Products.Get("img")!.ImageUrl);

        await f.Products.SaveImage("img", "image/png", 7, Png(), TestContext.CancellationToken);
        await f.Products.SaveImage("img", "image/png", 7, Png(), TestContext.CancellationToken);
        await f.Products.SaveImage("img", "image/jpeg", 2, new MemoryStream([1, 2]), TestContext.CancellationToken);
        Assert.AreEqual("01.png,02.png,03.jpg", Join.Of(f.Products.ListImages("img")));
        Assert.Contains("/products/img/images/01.png?v=", f.Products.Get("img")!.ImageUrl!);

        // 3 枚目を前へ → 02 になり、元の 02 は 03 に
        await f.Products.MoveImage("img", "03.jpg", -1);
        Assert.AreEqual("01.png,02.jpg,03.png", Join.Of(f.Products.ListImages("img")));
        // 端では何もしない
        await f.Products.MoveImage("img", "01.png", -1);
        Assert.AreEqual("01.png,02.jpg,03.png", Join.Of(f.Products.ListImages("img")));

        await f.Products.RemoveImage("img", "01.png");
        Assert.AreEqual("02.jpg,03.png", Join.Of(f.Products.ListImages("img")));
        Assert.Contains("02.jpg", f.Products.Get("img")!.ImageUrl!);
        // 次に足すと最大 + 1
        await f.Products.SaveImage("img", "image/png", 7, Png(), TestContext.CancellationToken);
        Assert.AreEqual("02.jpg,03.png,04.png", Join.Of(f.Products.ListImages("img")));

        await Assert.ThrowsAsync<ProductException>(async () => await f.Products.RemoveImage("img", "../etc/passwd"));
        await Assert.ThrowsAsync<ProductException>(async () => await f.Products.SaveImage("img", "image/svg+xml", 1, new MemoryStream([1]), TestContext.CancellationToken));
        await Assert.ThrowsAsync<ProductException>(async () => await f.Products.SaveImage("img", "image/png", 0, new MemoryStream(), TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task 同時に足した画像は別の番号になり上書きしない()
    {
        using var f = new Fixture();
        f.Products.Create("img", "画像", "100", null);
        f.Products.Create("dl", "品", "500", null);
        var p = new Products(f.Db, Path.Combine(f.Dir, "products")) { MaxBytes = 1000 };
        // ファイルのアップロードが錠を持っている間に 2 枚足す。番号を錠の外で決めると両方 01 になる
        var gate = new TaskCompletionSource();
        var upload = p.SaveFile("dl", "a.zip", new Held(gate.Task), TestContext.CancellationToken, 7);
        var first = p.SaveImage("img", "image/png", 7, Png(), TestContext.CancellationToken);
        var second = p.SaveImage("img", "image/png", 2, new MemoryStream([1, 2]), TestContext.CancellationToken);
        gate.SetResult();
        await Task.WhenAll(upload, first, second);
        Assert.AreEqual("01.png,02.png", Join.Of(f.Products.ListImages("img")));
        // どちらが先でも、2 枚とも元の大きさで残る
        Assert.AreEqual("2,7", Join.Of(f.Products.ListImages("img").Select(n => new FileInfo(p.ImagePath("img", n)).Length).Order()));
    }

    /// <summary>gate が開くまで読み終わらないストリーム</summary>
    sealed class Held(Task gate) : Stream
    {
        bool done;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await gate;
            if (done) return 0;
            done = true;
            Png().ToArray().CopyTo(buffer);
            return 7;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [TestMethod]
    public void 配信のcontent_typeは名前から_形式に合わない名前は配らない()
    {
        Assert.AreEqual("image/jpeg", Products.ImageMime("01.jpg"));
        Assert.AreEqual("image/avif", Products.ImageMime("12.avif"));
        Assert.IsNull(Products.ImageMime("image"));
        Assert.IsNull(Products.ImageMime("01.svg"));
        Assert.IsNull(Products.ImageMime("../x.png"));
    }

    [TestMethod]
    public void ファイルの置き場の外を指すslugや名前は使えない()
    {
        using var f = new Fixture();
        Assert.Throws<ProductException>(() => f.Products.FilePath("../x", "a.txt"));
        Assert.Throws<ProductException>(() => f.Products.ImagePath("Nope", "01.png"));
        // 名前のフォルダ部分は捨てて、商品のフォルダの中に収める
        Assert.AreEqual("files", Path.GetFileName(Path.GetDirectoryName(f.Products.FilePath("ok", "../../a.txt"))));
        // 名前が空ならフォルダを指すので使えない
        Assert.Throws<ProductException>(() => f.Products.FilePath("ok", ""));
    }

    [TestMethod]
    public async Task 配信する画像は置き場の一覧にある名前だけ()
    {
        using var f = new Fixture();
        f.Products.Create("img", "画像", "100", null);
        await f.Products.SaveImage("img", "image/png", 7, Png(), TestContext.CancellationToken);
        Assert.AreEqual(f.Products.ImagePath("img", "01.png"), f.Products.ServedImagePath("img", "01.png"));
        // 無い番号・置き場の外を指す名前・形式に合わないファイルは出さない
        File.WriteAllText(Path.Combine(f.Dir, "products", "img", "images", "x.png"), "x");
        foreach (var name in new[] { "02.png", "x.png", "../01.png", "..\\01.png", "images/01.png", "..", "" })
            Assert.IsNull(f.Products.ServedImagePath("img", name), name);
        // 画像がまだ無い商品は何も出さない
        f.Products.Create("empty", "空", "100", null);
        Assert.IsNull(f.Products.ServedImagePath("empty", "01.png"));
    }

    [TestMethod]
    public void PRODUCTS_DIRの末尾に区切りがあっても使える()
    {
        using var f = new Fixture();
        var products = new Products(f.Db, Path.Combine(f.Dir, "products") + Path.DirectorySeparatorChar);
        Assert.AreEqual("01.png", Path.GetFileName(products.ImagePath("ok", "01.png")));
    }

    [TestMethod]
    public void 割引率は偶数への丸めで_丸めて0なら0()
    {
        // 管理画面の予告 (Scripts/admin.ts の offPercent) も同じ値を出す (e2e の AdminTests)
        Assert.AreEqual(20, Catalog.OffPercent(1200, 1500));
        Assert.AreEqual(62, Catalog.OffPercent(75, 200));
        Assert.AreEqual(0, Catalog.OffPercent(999, 1000));
        Assert.AreEqual(0, Catalog.OffPercent(1500, 1500));
        Assert.AreEqual(0, Catalog.OffPercent(1500, null));
    }
}

using Noren.Data;
using Noren.Domain;

namespace Noren.Tests;

public class ProductsTests
{
    static readonly Products.Update Blank = new("x", "1", "", "", false, false, true, "0");

    [Test]
    [NotInParallel("env")]
    public async Task 最初の起動で種類ごとの見本が入る_二度目は入れない()
    {
        using var f = new Fixture();
        f.Products.SeedIfEmpty();
        var all = f.Products.List(all: true);
        await Assert.That(Join.Of(all.Select(p => $"{p.Slug}:{p.Kind}")))
            .IsEqualTo("sample-guide:download,sample-tshirt:goods,sample-ticket:ticket");
        // ダウンロードの見本はファイル付きで買える。T シャツはサイズを持つ
        await Assert.That(all[0].Available).IsTrue();
        await Assert.That(Join.Of(all[0].Files)).IsEqualTo("sample.txt");
        await Assert.That(Join.Of(all[1].Variants.Select(v => v.Name))).IsEqualTo("S,M,L,XL");
        await Assert.That(all[1].Product.PayOnSite).IsTrue();
        f.Products.SeedIfEmpty();
        await Assert.That(f.Products.List(all: true).Count).IsEqualTo(3);
    }

    [Test]
    [NotInParallel("env")]
    public async Task SAMPLE_PRODUCTSがfalseなら見本を入れない()
    {
        using var f = new Fixture();
        Environment.SetEnvironmentVariable("SAMPLE_PRODUCTS", "false");
        try
        {
            f.Products.SeedIfEmpty();
            await Assert.That(f.Products.List(all: true).Count).IsEqualTo(0);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SAMPLE_PRODUCTS", null);
        }
    }

    [Test]
    public async Task 入口の検証()
    {
        using var f = new Fixture();
        await Assert.That(() => f.Products.Create("Bad Slug", "x", "1", null)).Throws<ProductException>();
        await Assert.That(() => f.Products.Create("ok", "", "1", null)).Throws<ProductException>();
        await Assert.That(() => f.Products.Create("ok", "x", "-1", null)).Throws<ProductException>();
        await Assert.That(() => f.Products.Create("ok", "x", "1.5", null)).Throws<ProductException>();
        await Assert.That(() => f.Products.Create("ok", "x", "1", "food")).Throws<ProductException>().WithMessageContaining("種類");
        var p = await f.ReadyProduct("crud", "CRUD");
        await Assert.That(p.Available).IsTrue();
        await Assert.That(() => f.Products.Create("crud", "x", "1", null)).Throws<ProductException>().WithMessageContaining("もうあります");
        // 説明の CRLF は LF に寄せる (平文の説明)。当日払いはダウンロード商品には付かない
        f.Products.Save("crud", new("CRUD 2", "700", "1000", "説明\r\n2 行目", WindowsOnly: true, PayOnSite: true, Active: false, SortOrder: "9"));
        var after = f.Products.Get("crud")!;
        await Assert.That(after.Product.Description).IsEqualTo("説明\n2 行目");
        await Assert.That(after.DescriptionHtml).IsEqualTo("<p>説明<br>2 行目</p>");
        await Assert.That(after.Product.WindowsOnly).IsTrue();
        await Assert.That(after.Product.PayOnSite).IsFalse();
        await Assert.That(after.Active).IsFalse();
        await Assert.That(after.Available).IsFalse();
        await Assert.That(after.Product.ListPrice).IsEqualTo(1000);
        await Assert.That(after.Off).IsEqualTo(30);
        f.Products.Delete("crud");
        await Assert.That(f.Products.Get("crud")).IsNull();
    }

    [Test]
    public async Task 物販_種類を足す_名前を変える_並べ替える_消す()
    {
        using var f = new Fixture();
        f.Products.Create("shirt", "シャツ", "2000", Kind.Goods);
        await Assert.That(f.Products.Get("shirt")!.Available).IsTrue();
        f.Products.Save("shirt", Blank with { Name = "シャツ", Price = "2000", WindowsOnly = true, PayOnSite = true });
        await Assert.That(f.Products.Get("shirt")!.Product.WindowsOnly).IsFalse();
        await Assert.That(f.Products.Get("shirt")!.Product.PayOnSite).IsTrue();

        f.Products.AddVariants("shirt", "S\nM\r\nL、XL");
        string Names() => Join.Of(f.Products.Get("shirt")!.Variants.Select(v => v.Name));
        await Assert.That(Names()).IsEqualTo("S,M,L,XL");
        var vs = f.Products.Get("shirt")!.Variants;
        var s = vs[0].Id.ToString();
        var m = vs[1].Id.ToString();
        f.Products.MoveVariant("shirt", m, -1);
        await Assert.That(Names()).IsEqualTo("M,S,L,XL");
        // 端では何もしない
        f.Products.MoveVariant("shirt", m, -1);
        await Assert.That(Names()).IsEqualTo("M,S,L,XL");
        f.Products.RenameVariant("shirt", s, "SS");
        f.Products.RemoveVariant("shirt", m);
        await Assert.That(Names()).IsEqualTo("SS,L,XL");
        await Assert.That(() => f.Products.RenameVariant("shirt", "99999", "x")).Throws<ProductException>();
        await Assert.That(() => f.Products.AddVariants("shirt", "  ")).Throws<ProductException>();
        await Assert.That(() => f.Products.AddVariants("shirt", new string('a', 41))).Throws<ProductException>();
        // ダウンロード商品に種類は付かない・物販にファイルは送れない
        f.Products.Create("dl-x", "DL", "100", null);
        await Assert.That(() => f.Products.AddVariants("dl-x", "A")).Throws<ProductException>().WithMessageContaining("ダウンロード");
        await Assert.That(async () => await f.Products.SaveFile("shirt", "a.zip", new MemoryStream([1]), default)).Throws<ProductException>();
    }

    [Test]
    public async Task ファイル名はフォルダの中に収まるものだけ()
    {
        await Assert.That(Products.SafeFileName("C:\\Users\\x\\a b.zip")).IsEqualTo("a b.zip");
        await Assert.That(Products.SafeFileName("../etc/passwd")).IsEqualTo("passwd");
        await Assert.That(() => Products.SafeFileName("..")).Throws<ProductException>();
        await Assert.That(() => Products.SafeFileName(".hidden")).Throws<ProductException>();
        await Assert.That(() => Products.SafeFileName("x.uploading")).Throws<ProductException>();

        using var f = new Fixture();
        await f.ReadyProduct("names");
        await Assert.That(async () => await f.Products.SaveFile("names", "empty.zip", new MemoryStream(), default))
            .Throws<ProductException>().WithMessageContaining("空");
        var data = new byte[1_000_004];
        data[0] = 1;
        data[1] = 2;
        data[2] = 3;
        data[^1] = 9;
        await f.Products.SaveFile("names", "stream.bin", new MemoryStream(data), default);
        var written = await File.ReadAllBytesAsync(f.Products.FilePath("names", "stream.bin"));
        await Assert.That(written.Length).IsEqualTo(1_000_004);
        await Assert.That(written[^1]).IsEqualTo((byte)9);
        await Assert.That(File.Exists(f.Products.FilePath("names", "stream.bin") + ".uploading")).IsFalse();
        await Assert.That(Join.Of(f.Products.Get("names")!.Files)).IsEqualTo("data.zip,stream.bin");
        await Assert.That(async () => await f.Products.SaveFile("nope", "a.zip", new MemoryStream([1]), default)).Throws<ProductException>();
    }
}

public class ImagesTests
{
    static MemoryStream Png() => new([137, 80, 78, 71, 1, 2, 3]);

    [Test]
    public async Task 足した順に並び_1枚目が代表_動かす外すで番号が付け直される()
    {
        using var f = new Fixture();
        f.Products.Create("img", "画像", "100", null);
        await Assert.That(f.Products.Get("img")!.ImageUrl).IsNull();

        await f.Products.SaveImage("img", "image/png", 7, Png(), default);
        await f.Products.SaveImage("img", "image/png", 7, Png(), default);
        await f.Products.SaveImage("img", "image/jpeg", 2, new MemoryStream([1, 2]), default);
        await Assert.That(Join.Of(f.Products.ListImages("img"))).IsEqualTo("01.png,02.png,03.jpg");
        await Assert.That(f.Products.Get("img")!.ImageUrl).Contains("/products/img/images/01.png?v=");

        // 3 枚目を前へ → 02 になり、元の 02 は 03 に
        await f.Products.MoveImage("img", "03.jpg", -1);
        await Assert.That(Join.Of(f.Products.ListImages("img"))).IsEqualTo("01.png,02.jpg,03.png");
        // 端では何もしない
        await f.Products.MoveImage("img", "01.png", -1);
        await Assert.That(Join.Of(f.Products.ListImages("img"))).IsEqualTo("01.png,02.jpg,03.png");

        await f.Products.RemoveImage("img", "01.png");
        await Assert.That(Join.Of(f.Products.ListImages("img"))).IsEqualTo("02.jpg,03.png");
        await Assert.That(f.Products.Get("img")!.ImageUrl).Contains("02.jpg");
        // 次に足すと最大 + 1
        await f.Products.SaveImage("img", "image/png", 7, Png(), default);
        await Assert.That(Join.Of(f.Products.ListImages("img"))).IsEqualTo("02.jpg,03.png,04.png");

        await Assert.That(async () => await f.Products.RemoveImage("img", "../etc/passwd")).Throws<ProductException>();
        await Assert.That(async () => await f.Products.SaveImage("img", "image/svg+xml", 1, new MemoryStream([1]), default)).Throws<ProductException>();
        await Assert.That(async () => await f.Products.SaveImage("img", "image/png", 0, new MemoryStream(), default)).Throws<ProductException>();
    }

    [Test]
    public async Task 同時に足した画像は別の番号になり上書きしない()
    {
        using var f = new Fixture();
        f.Products.Create("img", "画像", "100", null);
        f.Products.Create("dl", "品", "500", null);
        var p = new Products(f.Db, Path.Combine(f.Dir, "products")) { MaxBytes = 1000 };
        // ファイルのアップロードが錠を持っている間に 2 枚足す。番号を錠の外で決めると両方 01 になる
        var gate = new TaskCompletionSource();
        var upload = p.SaveFile("dl", "a.zip", new Held(gate.Task), default, 7);
        var first = p.SaveImage("img", "image/png", 7, Png(), default);
        var second = p.SaveImage("img", "image/png", 2, new MemoryStream([1, 2]), default);
        gate.SetResult();
        await Task.WhenAll(upload, first, second);
        await Assert.That(Join.Of(f.Products.ListImages("img"))).IsEqualTo("01.png,02.png");
        // どちらが先でも、2 枚とも元の大きさで残る
        await Assert.That(Join.Of(f.Products.ListImages("img").Select(n => new FileInfo(p.ImagePath("img", n)).Length).Order())).IsEqualTo("2,7");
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

    [Test]
    public async Task 配信のcontent_typeは名前から_形式に合わない名前は配らない()
    {
        await Assert.That(Products.ImageMime("01.jpg")).IsEqualTo("image/jpeg");
        await Assert.That(Products.ImageMime("12.avif")).IsEqualTo("image/avif");
        await Assert.That(Products.ImageMime("image")).IsNull();
        await Assert.That(Products.ImageMime("01.svg")).IsNull();
        await Assert.That(Products.ImageMime("../x.png")).IsNull();
    }

    [Test]
    public async Task ファイルの置き場の外を指すslugや名前は使えない()
    {
        using var f = new Fixture();
        await Assert.That(() => f.Products.FilePath("../x", "a.txt")).Throws<ProductException>();
        await Assert.That(() => f.Products.ImagePath("Nope", "01.png")).Throws<ProductException>();
        // 名前のフォルダ部分は捨てて、商品のフォルダの中に収める
        await Assert.That(Path.GetFileName(Path.GetDirectoryName(f.Products.FilePath("ok", "../../a.txt")))).IsEqualTo("files");
        // 名前が空ならフォルダを指すので使えない
        await Assert.That(() => f.Products.FilePath("ok", "")).Throws<ProductException>();
    }

    [Test]
    public async Task PRODUCTS_DIRの末尾に区切りがあっても使える()
    {
        using var f = new Fixture();
        var products = new Products(f.Db, Path.Combine(f.Dir, "products") + Path.DirectorySeparatorChar);
        await Assert.That(Path.GetFileName(products.ImagePath("ok", "01.png"))).IsEqualTo("01.png");
    }

    [Test]
    public async Task 割引率は偶数への丸めで_丸めて0なら0()
    {
        // 管理画面の予告 (Scripts/admin.ts の offPercent) も同じ値を出す (e2e の AdminTests)
        await Assert.That(Catalog.OffPercent(1200, 1500)).IsEqualTo(20);
        await Assert.That(Catalog.OffPercent(75, 200)).IsEqualTo(62);
        await Assert.That(Catalog.OffPercent(999, 1000)).IsEqualTo(0);
        await Assert.That(Catalog.OffPercent(1500, 1500)).IsEqualTo(0);
        await Assert.That(Catalog.OffPercent(1500, null)).IsEqualTo(0);
    }
}

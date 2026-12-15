using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Noren.Data;
using Noren.Domain;
using Noren.Services;

namespace Noren.Tests;

/// <summary>セルフホストの店を取り込む (docs/saas.md の「PR 19」)。statx を使うので Linux で流す</summary>
[TestClass]
public class ShopImportTests
{
    static readonly long Day = (long)TimeSpan.FromDays(1).TotalMilliseconds;

    static string Hash(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    sealed class World : IDisposable
    {
        public AdminLoginTests.Platform P { get; } = new();
        public string Shop { get; }
        public string Placed { get; }
        public string OldDb => Path.Combine(Placed, "noren.db");
        public string OldFiles => Path.Combine(Placed, "products");
        public StringWriter Out { get; } = new();
        /// <summary>古いアプリが開いたままの接続 (プールを通さない。ほかのテストがプールを空けても閉じない)。書いたものは -wal に残る</summary>
        public SqliteConnection Old { get; }
        public long Now { get; } = Clock.Now();
        public string PaidCode { get; } = Rand.Code();
        public string SaasCode { get; } = Rand.Code();

        public World(bool seed = true)
        {
            Shop = P.Shops.Create("imp");
            Placed = Path.Combine(P.Dir, "placed");
            Directory.CreateDirectory(OldFiles);
            Old = new SqliteConnection($"Data Source={OldDb};Pooling=False");
            Old.Open();
            Old.Execute("PRAGMA journal_mode = WAL");
            Old.Execute("PRAGMA wal_autocheckpoint = 0");
            Migrations.Run(Old, Migrations.Shop);
            if (!seed) return;
            Exec($"""
                INSERT INTO product (slug, kind, name, price, createdAt, updatedAt) VALUES ('dl', 'download', '本', 500, {Now - Day}, {Now - Day});
                INSERT INTO product (slug, kind, name, price, listPrice, createdAt, updatedAt) VALUES ('tee', 'goods', 'T シャツ', 2500, 3000, {Now - Day}, {Now - Day});
                INSERT INTO variant (id, productSlug, name, sortOrder) VALUES (7, 'tee', 'M', 1);
                INSERT INTO purchase (id, token, code, channel, method, status, sessionId, email, amount, createdAt, paidAt, buyerKey, feeAmount)
                  VALUES (40, '{Rand.Token()}', '{PaidCode}', 'online', 'paypay_x', 'paid', 'cs_old_1', 'a@example.test', 500, {Now - Day}, {Now - Day}, 'buyer-x', 50);
                INSERT INTO purchase_item (id, purchaseId, productSlug, productName, kind, price, count) VALUES (90, 40, 'dl', '本', 'download', 500, 1);
                INSERT INTO purchase (id, token, code, channel, method, status, sessionId, amount, createdAt, expiresAt)
                  VALUES (41, '{Rand.Token()}', '{Rand.Code()}', 'online', 'stripe', 'open', 'cs_old_2', 2500, {Now - 10 * Day}, {Now - 9 * Day});
                INSERT INTO purchase (id, token, code, channel, method, status, sessionId, amount, createdAt, expiresAt)
                  VALUES (42, '{Rand.Token()}', '{Rand.Code()}', 'online', 'konbini', 'pending', 'cs_old_3', 2500, {Now - 10 * Day}, {Now - 5 * Day});
                INSERT INTO setting (key, value) VALUES ('name', '古い店');
                """);
            Write("dl/files/book.pdf", "pdf");
            Write("dl/files/book.pdf.uploading", "half");
            Write("dl/images/01.png", "png");
            Write("dl/images/notes.txt", "skip");
            Write("tee/images/01.jpg", "jpg");
        }

        public void Exec(string sql) => Old.Execute(sql);

        public void Write(string relative, string text)
        {
            var path = Path.Combine(OldFiles, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public int Run(params string[] failed) => new ShopImport(P.Shops, Out).Run("imp", OldDb, OldFiles, failed.ToHashSet(StringComparer.Ordinal));

        public ShopContext Ctx => P.Shops.ForBackground(Shop, "test");

        public long ShopScalar(string sql)
        {
            using var c = Ctx.Db.Open();
            return c.ExecuteScalar<long>(sql);
        }

        public string? Status(long id)
        {
            using var c = Ctx.Db.Open();
            return c.ExecuteScalar<string?>("SELECT status FROM purchase WHERE id = @id", Sql.Args(new { id }));
        }

        public string ShopFile(string relative) => Path.Combine(Ctx.ProductsDir, relative);

        public int Leftovers => Directory.EnumerateDirectories(Path.Combine(P.Config.ShopsDir, Shop), "import-*").Count();

        public void Dispose()
        {
            Old.Dispose();
            P.Dispose();
        }
    }

    /// <summary>断ったときは店に行もファイルも無く、招待は消え、一時のフォルダも残らない</summary>
    static async Task RefusedClean(World w)
    {
        Assert.AreEqual(0, w.ShopScalar("SELECT (SELECT COUNT(*) FROM product) + (SELECT COUNT(*) FROM purchase) + (SELECT COUNT(*) FROM setting)"));
        Assert.IsFalse(Directory.Exists(w.Ctx.ProductsDir) && Directory.EnumerateFileSystemEntries(w.Ctx.ProductsDir).Any());
        Assert.AreEqual(0, w.Leftovers);
        Assert.AreEqual(0, w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'shop.import'"));
    }

    [TestMethod]
    public void 行と設定とファイルを写し_払われない注文は終わらせる()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new World();
        // 古いアプリの残した -wal の中身も写る
        w.Exec($"INSERT INTO variant (id, productSlug, name, sortOrder) VALUES (8, 'tee', 'L', 2)");
        Assert.IsGreaterThan(0, new FileInfo(w.OldDb + "-wal").Length);
        // 最初の owner の招待 (PR 12b) と、前に落ちた取り込みの残りのファイル
        w.P.Exec($"INSERT INTO invite (tokenHash, shopId, email, role, createdBy, createdAt, expiresAt) VALUES ('h', '{w.Shop}', '', 'owner', 1, 1, 9999999999999)");
        Directory.CreateDirectory(w.ShopFile("junk"));
        File.WriteAllText(w.ShopFile("junk/x"), "x");
        var before = Hash(w.OldDb) + Hash(w.OldDb + "-wal");

        Assert.AreEqual(0, w.Run());

        Assert.AreEqual(2, w.ShopScalar("SELECT COUNT(*) FROM product"));
        Assert.AreEqual(3000, w.ShopScalar("SELECT listPrice FROM product WHERE slug = 'tee'"));
        Assert.AreEqual(2, w.ShopScalar("SELECT COUNT(*) FROM variant WHERE id IN (7, 8)"));
        Assert.AreEqual(1, w.ShopScalar("SELECT COUNT(*) FROM purchase_item WHERE id = 90 AND purchaseId = 40"));
        // 版 1 に無い列は落ちる。知らない method はそのまま
        Assert.AreEqual(1, w.ShopScalar("SELECT COUNT(*) FROM purchase WHERE id = 40 AND method = 'paypay_x' AND buyerKey IS NULL AND feeAmount IS NULL"));
        Assert.AreEqual(Status.Expired, w.Status(41));
        Assert.AreEqual(Status.Failed, w.Status(42));
        Assert.AreEqual("古い店", new Settings(w.Ctx.Db).Shop().Name);
        Assert.AreEqual("pdf", File.ReadAllText(w.ShopFile("dl/files/book.pdf")));
        Assert.IsTrue(File.Exists(w.ShopFile("dl/images/01.png")));
        Assert.IsTrue(File.Exists(w.ShopFile("tee/images/01.jpg")));
        Assert.IsFalse(File.Exists(w.ShopFile("dl/files/book.pdf.uploading")));
        Assert.IsFalse(File.Exists(w.ShopFile("dl/images/notes.txt")));
        Assert.IsFalse(Directory.Exists(w.ShopFile("junk")));
        Assert.AreEqual(0, w.Leftovers);
        Assert.AreEqual(before, Hash(w.OldDb) + Hash(w.OldDb + "-wal"));
        Assert.AreEqual(0, w.P.Scalar($"SELECT COUNT(*) FROM invite WHERE shopId = '{w.Shop}'"));
        Assert.AreEqual(1, w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'shop.import'"));

        // やり直しは「済み」: 記録が無ければ書いて 0。ファイルは残る
        w.P.Exec("DELETE FROM audit WHERE action = 'shop.import'");
        Assert.AreEqual(0, w.Run());
        Assert.AreEqual(1, w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'shop.import'"));
        Assert.AreEqual(0, w.Run());
        Assert.AreEqual(1, w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'shop.import'"));
        Assert.IsTrue(File.Exists(w.ShopFile("dl/files/book.pdf")));
    }

    [TestMethod]
    public void 版1のDBと設定だけのDBも取り込め_設定だけならやり直せる()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new World(seed: false);
        // 版を持たない古い DB (TS の版も同じ形)
        w.Old.Close();
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(w.OldDb + suffix);
        using (var c = new SqliteConnection($"Data Source={w.OldDb};Pooling=False"))
        {
            c.Open();
            c.Execute(Db.Ddl);
            c.Execute("INSERT INTO setting (key, value) VALUES ('name', '版 1 の店'), ('links', '[{\"label\":\"X\",\"href\":\"https://x.example\"}]')");
        }
        Assert.AreEqual(0, w.Run());
        Assert.AreEqual(0, w.Run());
        var shop = new Settings(w.Ctx.Db).Shop();
        Assert.AreEqual("版 1 の店", shop.Name);
        Assert.AreEqual("https://x.example", shop.Links.Single().Href);
        Assert.AreEqual(1, w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'shop.import'"));
    }

    public static IEnumerable<(string Sql, string Why)> BadDbs() =>
    [
        ("PRAGMA user_version = 99", "新しい版"),
        ("CREATE TRIGGER t AFTER INSERT ON product BEGIN SELECT 1; END", "トリガー"),
        ("CREATE VIEW v AS SELECT 1", "ビュー"),
        ("UPDATE product SET price = 'x' WHERE slug = 'dl'", "型"),
        ("UPDATE product SET kind = 'car' WHERE slug = 'dl'", "種類"),
        ("UPDATE purchase_item SET productSlug = 'A B'", "slug の形"),
        ("UPDATE product SET price = -1 WHERE slug = 'tee'", "負の値段"),
        ("UPDATE purchase_item SET count = 0", "数"),
        ($"UPDATE product SET createdAt = {Clock.Now() + Day} WHERE slug = 'dl'", "先の createdAt"),
        ("UPDATE purchase SET status = 'weird' WHERE id = 40", "状態"),
        ("UPDATE purchase SET channel = 'phone' WHERE id = 40", "channel"),
        ("UPDATE purchase SET token = 'short' WHERE id = 40", "token の形"),
        ("UPDATE purchase SET code = 'O0O0O0O0O0O0' WHERE id = 40", "code の形"),
        ($"UPDATE purchase SET method = '{new string('m', 65)}' WHERE id = 40", "長い method"),
        ($"UPDATE purchase SET expiresAt = {Clock.Now() - Day} WHERE id = 41", "期限から 3 日の内の open"),
        ("UPDATE purchase SET expiresAt = NULL WHERE id = 42", "expiresAt の無い online の pending"),
        ($"UPDATE setting SET value = '{new string('n', 61)}' WHERE key = 'name'", "保存を通らない設定"),
    ];

    [TestMethod]
    [DynamicData(nameof(BadDbs))]
    public async Task 信用できないDBは断り_店に何も書かない(string sql, string why)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new World();
        w.Exec(sql);
        Assert.AreEqual(1, w.Run(), why);
        await RefusedClean(w);
    }

    [TestMethod]
    public async Task 払われうる注文はfailedにcodeを渡せば終わらせて写す_知らないcodeは断る()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new World();
        var code = Rand.Code();
        w.Exec($"INSERT INTO purchase (id, token, code, channel, method, status, amount, createdAt) VALUES (43, '{Rand.Token()}', '{code}', 'online', 'customer_balance', 'pending', 100, {w.Now - Day})");
        Assert.AreEqual(1, w.Run());
        Assert.AreEqual(1, w.Run("NOTACODE2345"));
        await RefusedClean(w);
        Assert.AreEqual(0, w.Run(code));
        Assert.AreEqual(Status.Failed, w.Status(43));
    }

    [TestMethod]
    public async Task メンバーの居る店と知らないslugは断る()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new World();
        var user = w.P.Admins.SignedIn(AdminLogin.Google, "u", "u");
        w.P.Admins.AddMember(w.Shop, user, "owner");
        Assert.AreEqual(1, w.Run());
        Assert.AreEqual(1, new ShopImport(w.P.Shops, w.Out).Run("nothing", w.OldDb, w.OldFiles, new HashSet<string>()));
        await RefusedClean(w);
    }

    static void HardLink(string target, string link)
    {
        using var p = Process.Start("ln", [target, link])!;
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException("ln が落ちました");
    }

    [TestMethod]
    [DataRow("db-symlink")]
    [DataRow("wal-symlink")]
    [DataRow("wal-hardlink")]
    [DataRow("file-symlink")]
    [DataRow("file-hardlink")]
    [DataRow("dir-symlink")]
    [DataRow("bad-name")]
    public async Task リンクと使えない名前は断り_control_dbには触れない(string kind)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new World();
        var control = w.P.Config.ControlPath;
        var outside = Path.Combine(w.P.Dir, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret"), "secret");
        string db = w.OldDb;
        switch (kind)
        {
            case "db-symlink":
                db = Path.Combine(w.Placed, "link.db");
                File.CreateSymbolicLink(db, w.OldDb);
                break;
            case "wal-symlink":
                File.Delete(w.OldDb + "-wal");
                File.CreateSymbolicLink(w.OldDb + "-wal", control + "-wal");
                break;
            case "wal-hardlink":
                File.Delete(w.OldDb + "-wal");
                HardLink(control, w.OldDb + "-wal");
                break;
            case "file-symlink":
                File.CreateSymbolicLink(Path.Combine(w.OldFiles, "dl", "files", "secret"), Path.Combine(outside, "secret"));
                break;
            case "file-hardlink":
                HardLink(Path.Combine(outside, "secret"), Path.Combine(w.OldFiles, "dl", "files", "secret"));
                break;
            case "dir-symlink":
                Directory.Delete(Path.Combine(w.OldFiles, "tee", "images"), recursive: true);
                Directory.CreateSymbolicLink(Path.Combine(w.OldFiles, "tee", "images"), outside);
                break;
            case "bad-name":
                w.Write("dl/files/.hidden", "x");
                break;
        }
        var controlBefore = w.P.Scalar("SELECT COUNT(*) FROM shop");

        Assert.AreEqual(1, new ShopImport(w.P.Shops, w.Out).Run("imp", db, w.OldFiles, new HashSet<string>()), kind);
        await RefusedClean(w);
        Assert.AreEqual(controlBefore, w.P.Scalar("SELECT COUNT(*) FROM shop"));
    }

    [TestMethod]
    public void 取り込んだ注文はownerだけが返金済みにでき_戻せる()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new World();
        // saas の Checkout の注文 (feeAmount を持つ)。取り込みのあとに店が受けたもの
        Assert.AreEqual(0, w.Run());
        using (var c = w.Ctx.Db.Open())
            c.Execute($"INSERT INTO purchase (token, code, channel, method, status, sessionId, amount, createdAt, feeAmount) VALUES ('{Rand.Token()}', '{w.SaasCode}', 'online', 'stripe', 'paid', 'cs_new', 100, {w.Now}, 10)");
        var orders = new Orders(w.Ctx.Db);
        var owner = w.P.Admins.SignedIn(AdminLogin.Google, "o", "o");
        w.P.Admins.AddMember(w.Shop, owner, "owner");
        var staff = w.P.Admins.SignedIn(AdminLogin.Google, "s", "s");
        w.P.Admins.AddMember(w.Shop, staff, "admin");
        var ownerSession = w.P.Admins.CreateSession(w.Shop, owner);
        var adminSession = w.P.Admins.CreateSession(w.Shop, staff);

        Assert.IsTrue(Orders.Imported(orders.ByCode(w.PaidCode)!));
        Assert.IsFalse(Orders.Imported(orders.ByCode(w.SaasCode)!));
        Assert.AreEqual(Admins.Outcome.Forbidden, w.P.Admins.SetImportedRefunded(adminSession, w.Shop, orders, w.PaidCode, true));
        Assert.AreEqual(Admins.Outcome.Invalid, w.P.Admins.SetImportedRefunded(ownerSession, w.Shop, orders, w.SaasCode, true));
        Assert.AreEqual(Admins.Outcome.Invalid, w.P.Admins.SetImportedRefunded(ownerSession, w.Shop, orders, w.PaidCode, false));
        Assert.AreEqual(Admins.Outcome.Done, w.P.Admins.SetImportedRefunded(ownerSession, w.Shop, orders, w.PaidCode, true));
        Assert.AreEqual(Status.Refunded, orders.ByCode(w.PaidCode)!.Status);
        Assert.AreEqual(Admins.Outcome.Invalid, w.P.Admins.SetImportedRefunded(ownerSession, w.Shop, orders, w.PaidCode, true));
        Assert.AreEqual(Admins.Outcome.Done, w.P.Admins.SetImportedRefunded(ownerSession, w.Shop, orders, w.PaidCode, false));
        Assert.AreEqual(Status.Paid, orders.ByCode(w.PaidCode)!.Status);
        Assert.AreEqual(Status.Paid, orders.ByCode(w.SaasCode)!.Status);
        Assert.AreEqual(2, w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action IN ('order.refund', 'order.unrefund')"));
    }
}

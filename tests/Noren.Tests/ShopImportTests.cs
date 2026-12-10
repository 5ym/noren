using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Noren.Data;
using Noren.Domain;
using Noren.Services;

namespace Noren.Tests;

/// <summary>セルフホストの店を取り込む (docs/saas.md の「PR 19」)。statx を使うので Linux で流す</summary>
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
        await Assert.That(w.ShopScalar("SELECT (SELECT COUNT(*) FROM product) + (SELECT COUNT(*) FROM purchase) + (SELECT COUNT(*) FROM setting)")).IsEqualTo(0);
        await Assert.That(Directory.Exists(w.Ctx.ProductsDir) && Directory.EnumerateFileSystemEntries(w.Ctx.ProductsDir).Any()).IsFalse();
        await Assert.That(w.Leftovers).IsEqualTo(0);
        await Assert.That(w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'shop.import'")).IsEqualTo(0);
    }

    [Test]
    public async Task 行と設定とファイルを写し_払われない注文は終わらせる()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new World();
        // 古いアプリの残した -wal の中身も写る
        w.Exec($"INSERT INTO variant (id, productSlug, name, sortOrder) VALUES (8, 'tee', 'L', 2)");
        await Assert.That(new FileInfo(w.OldDb + "-wal").Length).IsGreaterThan(0);
        // 最初の owner の招待 (PR 12b) と、前に落ちた取り込みの残りのファイル
        w.P.Exec($"INSERT INTO invite (tokenHash, shopId, email, role, createdBy, createdAt, expiresAt) VALUES ('h', '{w.Shop}', '', 'owner', 1, 1, 9999999999999)");
        Directory.CreateDirectory(w.ShopFile("junk"));
        File.WriteAllText(w.ShopFile("junk/x"), "x");
        var before = Hash(w.OldDb) + Hash(w.OldDb + "-wal");

        await Assert.That(w.Run()).IsEqualTo(0);

        await Assert.That(w.ShopScalar("SELECT COUNT(*) FROM product")).IsEqualTo(2);
        await Assert.That(w.ShopScalar("SELECT listPrice FROM product WHERE slug = 'tee'")).IsEqualTo(3000);
        await Assert.That(w.ShopScalar("SELECT COUNT(*) FROM variant WHERE id IN (7, 8)")).IsEqualTo(2);
        await Assert.That(w.ShopScalar("SELECT COUNT(*) FROM purchase_item WHERE id = 90 AND purchaseId = 40")).IsEqualTo(1);
        // 版 1 に無い列は落ちる。知らない method はそのまま
        await Assert.That(w.ShopScalar("SELECT COUNT(*) FROM purchase WHERE id = 40 AND method = 'paypay_x' AND buyerKey IS NULL AND feeAmount IS NULL")).IsEqualTo(1);
        await Assert.That(w.Status(41)).IsEqualTo(Status.Expired);
        await Assert.That(w.Status(42)).IsEqualTo(Status.Failed);
        await Assert.That(new Settings(w.Ctx.Db).Shop().Name).IsEqualTo("古い店");
        await Assert.That(File.ReadAllText(w.ShopFile("dl/files/book.pdf"))).IsEqualTo("pdf");
        await Assert.That(File.Exists(w.ShopFile("dl/images/01.png"))).IsTrue();
        await Assert.That(File.Exists(w.ShopFile("tee/images/01.jpg"))).IsTrue();
        await Assert.That(File.Exists(w.ShopFile("dl/files/book.pdf.uploading"))).IsFalse();
        await Assert.That(File.Exists(w.ShopFile("dl/images/notes.txt"))).IsFalse();
        await Assert.That(Directory.Exists(w.ShopFile("junk"))).IsFalse();
        await Assert.That(w.Leftovers).IsEqualTo(0);
        await Assert.That(Hash(w.OldDb) + Hash(w.OldDb + "-wal")).IsEqualTo(before);
        await Assert.That(w.P.Scalar($"SELECT COUNT(*) FROM invite WHERE shopId = '{w.Shop}'")).IsEqualTo(0);
        await Assert.That(w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'shop.import'")).IsEqualTo(1);

        // やり直しは「済み」: 記録が無ければ書いて 0。ファイルは残る
        w.P.Exec("DELETE FROM audit WHERE action = 'shop.import'");
        await Assert.That(w.Run()).IsEqualTo(0);
        await Assert.That(w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'shop.import'")).IsEqualTo(1);
        await Assert.That(w.Run()).IsEqualTo(0);
        await Assert.That(w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'shop.import'")).IsEqualTo(1);
        await Assert.That(File.Exists(w.ShopFile("dl/files/book.pdf"))).IsTrue();
    }

    [Test]
    public async Task 版1のDBと設定だけのDBも取り込め_設定だけならやり直せる()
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
        await Assert.That(w.Run()).IsEqualTo(0);
        await Assert.That(w.Run()).IsEqualTo(0);
        var shop = new Settings(w.Ctx.Db).Shop();
        await Assert.That(shop.Name).IsEqualTo("版 1 の店");
        await Assert.That(shop.Links.Single().Href).IsEqualTo("https://x.example");
        await Assert.That(w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'shop.import'")).IsEqualTo(1);
    }

    public static IEnumerable<Func<(string Sql, string Why)>> BadDbs() =>
    [
        () => ("PRAGMA user_version = 99", "新しい版"),
        () => ("CREATE TRIGGER t AFTER INSERT ON product BEGIN SELECT 1; END", "トリガー"),
        () => ("CREATE VIEW v AS SELECT 1", "ビュー"),
        () => ("UPDATE product SET price = 'x' WHERE slug = 'dl'", "型"),
        () => ("UPDATE product SET kind = 'car' WHERE slug = 'dl'", "種類"),
        () => ("UPDATE purchase_item SET productSlug = 'A B'", "slug の形"),
        () => ("UPDATE product SET price = -1 WHERE slug = 'tee'", "負の値段"),
        () => ("UPDATE purchase_item SET count = 0", "数"),
        () => ($"UPDATE product SET createdAt = {Clock.Now() + Day} WHERE slug = 'dl'", "先の createdAt"),
        () => ("UPDATE purchase SET status = 'weird' WHERE id = 40", "状態"),
        () => ("UPDATE purchase SET channel = 'phone' WHERE id = 40", "channel"),
        () => ("UPDATE purchase SET token = 'short' WHERE id = 40", "token の形"),
        () => ("UPDATE purchase SET code = 'O0O0O0O0O0O0' WHERE id = 40", "code の形"),
        () => ($"UPDATE purchase SET method = '{new string('m', 65)}' WHERE id = 40", "長い method"),
        () => ($"UPDATE purchase SET expiresAt = {Clock.Now() - Day} WHERE id = 41", "期限から 3 日の内の open"),
        () => ("UPDATE purchase SET expiresAt = NULL WHERE id = 42", "expiresAt の無い online の pending"),
        () => ($"UPDATE setting SET value = '{new string('n', 61)}' WHERE key = 'name'", "保存を通らない設定"),
    ];

    [Test]
    [MethodDataSource(nameof(BadDbs))]
    public async Task 信用できないDBは断り_店に何も書かない(string sql, string why)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new World();
        w.Exec(sql);
        await Assert.That(w.Run()).IsEqualTo(1).Because(why);
        await RefusedClean(w);
    }

    [Test]
    public async Task 払われうる注文はfailedにcodeを渡せば終わらせて写す_知らないcodeは断る()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new World();
        var code = Rand.Code();
        w.Exec($"INSERT INTO purchase (id, token, code, channel, method, status, amount, createdAt) VALUES (43, '{Rand.Token()}', '{code}', 'online', 'customer_balance', 'pending', 100, {w.Now - Day})");
        await Assert.That(w.Run()).IsEqualTo(1);
        await Assert.That(w.Run("NOTACODE2345")).IsEqualTo(1);
        await RefusedClean(w);
        await Assert.That(w.Run(code)).IsEqualTo(0);
        await Assert.That(w.Status(43)).IsEqualTo(Status.Failed);
    }

    [Test]
    public async Task メンバーの居る店と知らないslugは断る()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new World();
        var user = w.P.Admins.SignedIn(AdminLogin.Google, "u", "u");
        w.P.Admins.AddMember(w.Shop, user, "owner");
        await Assert.That(w.Run()).IsEqualTo(1);
        await Assert.That(new ShopImport(w.P.Shops, w.Out).Run("nothing", w.OldDb, w.OldFiles, new HashSet<string>())).IsEqualTo(1);
        await RefusedClean(w);
    }

    static void HardLink(string target, string link)
    {
        using var p = Process.Start("ln", [target, link])!;
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException("ln が落ちました");
    }

    public static IEnumerable<Func<string>> BadFiles() =>
    [
        () => "db-symlink",
        () => "wal-symlink",
        () => "wal-hardlink",
        () => "file-symlink",
        () => "file-hardlink",
        () => "dir-symlink",
        () => "bad-name",
    ];

    [Test]
    [MethodDataSource(nameof(BadFiles))]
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

        await Assert.That(new ShopImport(w.P.Shops, w.Out).Run("imp", db, w.OldFiles, new HashSet<string>())).IsEqualTo(1).Because(kind);
        await RefusedClean(w);
        await Assert.That(w.P.Scalar("SELECT COUNT(*) FROM shop")).IsEqualTo(controlBefore);
    }

    [Test]
    public async Task 取り込んだ注文はownerだけが返金済みにでき_戻せる()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new World();
        // saas の Checkout の注文 (feeAmount を持つ)。取り込みのあとに店が受けたもの
        await Assert.That(w.Run()).IsEqualTo(0);
        using (var c = w.Ctx.Db.Open())
            c.Execute($"INSERT INTO purchase (token, code, channel, method, status, sessionId, amount, createdAt, feeAmount) VALUES ('{Rand.Token()}', '{w.SaasCode}', 'online', 'stripe', 'paid', 'cs_new', 100, {w.Now}, 10)");
        var orders = new Orders(w.Ctx.Db);
        var owner = w.P.Admins.SignedIn(AdminLogin.Google, "o", "o");
        w.P.Admins.AddMember(w.Shop, owner, "owner");
        var staff = w.P.Admins.SignedIn(AdminLogin.Google, "s", "s");
        w.P.Admins.AddMember(w.Shop, staff, "admin");
        var ownerSession = w.P.Admins.CreateSession(w.Shop, owner);
        var adminSession = w.P.Admins.CreateSession(w.Shop, staff);

        await Assert.That(Orders.Imported(orders.ByCode(w.PaidCode)!)).IsTrue();
        await Assert.That(Orders.Imported(orders.ByCode(w.SaasCode)!)).IsFalse();
        await Assert.That(w.P.Admins.SetImportedRefunded(adminSession, w.Shop, orders, w.PaidCode, true)).IsEqualTo(Admins.Outcome.Forbidden);
        await Assert.That(w.P.Admins.SetImportedRefunded(ownerSession, w.Shop, orders, w.SaasCode, true)).IsEqualTo(Admins.Outcome.Invalid);
        await Assert.That(w.P.Admins.SetImportedRefunded(ownerSession, w.Shop, orders, w.PaidCode, false)).IsEqualTo(Admins.Outcome.Invalid);
        await Assert.That(w.P.Admins.SetImportedRefunded(ownerSession, w.Shop, orders, w.PaidCode, true)).IsEqualTo(Admins.Outcome.Done);
        await Assert.That(orders.ByCode(w.PaidCode)!.Status).IsEqualTo(Status.Refunded);
        await Assert.That(w.P.Admins.SetImportedRefunded(ownerSession, w.Shop, orders, w.PaidCode, true)).IsEqualTo(Admins.Outcome.Invalid);
        await Assert.That(w.P.Admins.SetImportedRefunded(ownerSession, w.Shop, orders, w.PaidCode, false)).IsEqualTo(Admins.Outcome.Done);
        await Assert.That(orders.ByCode(w.PaidCode)!.Status).IsEqualTo(Status.Paid);
        await Assert.That(orders.ByCode(w.SaasCode)!.Status).IsEqualTo(Status.Paid);
        await Assert.That(w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action IN ('order.refund', 'order.unrefund')")).IsEqualTo(2);
    }
}

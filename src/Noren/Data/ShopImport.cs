using System.Text.Json.Nodes;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using Noren.Domain;

namespace Noren.Data;

/// <summary>取り込みを断る理由 (運用者に出す)</summary>
public sealed class ImportException(string message) : Exception(message);

/// <summary>
/// セルフホストの店の DB とファイルを、saas の空の店に写す (docs/saas.md の「PR 19」)。
/// 古い DB とファイルは信用しない。読んだものは毎回新しく作る import-&lt;乱数&gt;/ に写し、DB は写しだけを開く
/// </summary>
public sealed partial class ShopImport(Shops shops, TextWriter output)
{
    /// <summary>Stripe の Webhook が送り直す間。期限からこれを過ぎた open・pending は払われない</summary>
    static readonly long RetryWindow = (long)TimeSpan.FromDays(3).TotalMilliseconds;

    /// <summary>expiresAt の無い注文の期限 (作ってから。Checkout の Session と同じ)</summary>
    static readonly long SessionTtl = (long)TimeSpan.FromHours(24).TotalMilliseconds;

    static readonly string[] Tables = ["product", "variant", "purchase", "purchase_item", "setting"];

    static readonly HashSet<string> Statuses =
        [Status.Open, Status.Pending, Status.Unpaid, Status.Paid, Status.Failed, Status.Expired, Status.Refunded];

    /// <summary>注文のページの鍵の形 (Rand.Token の 32 バイト)</summary>
    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
    private static partial Regex TokenShape();

    /// <summary>dotnet Noren.dll import-shop &lt;slug&gt; &lt;noren.db&gt; &lt;PRODUCTS_DIR&gt; [--failed &lt;code,…&gt;]。済めば 0、断れば 1</summary>
    public static int RunCommand(string[] args, TextWriter output)
    {
        HashSet<string> failed = new(StringComparer.Ordinal);
        if (args is [_, _, _, "--failed", var list]) failed.UnionWith(list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        else if (args.Length != 3)
        {
            output.WriteLine("使い方: import-shop <slug> <noren.db> <PRODUCTS_DIR> [--failed <code,…>]");
            return 1;
        }
        if (SaasConfig.FromEnvironment() is not { } saas)
        {
            output.WriteLine("import-shop は NOREN_MODE=saas で、アプリと同じ環境変数で動かします");
            return 1;
        }
        using var logs = LoggerFactory.Create(b => b.AddSimpleConsole());
        return new ShopImport(Shops.Open(saas, logs.CreateLogger<Shops>()), output).Run(args[0], args[1], args[2], failed);
    }

    public int Run(string slug, string dbPath, string productsDir, IReadOnlySet<string> failed)
    {
        try
        {
            output.WriteLine(Import(slug, dbPath, productsDir, failed));
            return 0;
        }
        // 古い DB の形が違う (列が無い・同じ key が 2 つ) ときも SQLite と辞書の例外で断る
        catch (Exception e) when (e is ImportException or SqliteException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            output.WriteLine($"断りました: {e.Message}");
            return 1;
        }
    }

    enum State { InUse, Done, Empty }

    /// <summary>
    /// 店の状態 (ここだけで決める)。メンバーが居れば使っている。メンバーが 0 人で商品か注文があれば取り込み済み
    /// (行のトランザクションは 1 つで、メンバーが 0 人の間は誰も店に書かない)。どちらも無ければ空
    /// </summary>
    static State StateOf(long members, long rows) => members > 0 ? State.InUse : rows > 0 ? State.Done : State.Empty;

    static long Members(SqliteConnection c, SqliteTransaction? tx, string id) =>
        c.ExecuteScalar<long>("SELECT COUNT(*) FROM member WHERE shopId = @id", Sql.Args(new { id }), tx);

    static long Rows(SqliteConnection c, SqliteTransaction? tx) =>
        c.ExecuteScalar<long>("SELECT (SELECT COUNT(*) FROM product) + (SELECT COUNT(*) FROM purchase)", null, tx);

    string Import(string slug, string dbPath, string productsDir, IReadOnlySet<string> failed)
    {
        if (!OperatingSystem.IsLinux()) throw new ImportException("Linux でだけ動きます");
        string id;
        long members;
        using (var c = shops.Control.Open())
        {
            id = c.ExecuteScalar<string?>("SELECT id FROM shop WHERE slug = @slug", Sql.Args(new { slug }))
                ?? throw new ImportException($"今の正式な slug が {slug} の店はありません");
            members = Members(c, null, id);
        }
        var shop = shops.ForBackground(id, "import-shop");
        long rows;
        using (var c = shop.Db.Open()) rows = Rows(c, null);
        switch (StateOf(members, rows))
        {
            case State.InUse:
                throw new ImportException("店にメンバーが居ます (取り込めるのは、作ったまま誰も入っていない店だけです)");
            case State.Done:
                AuditOnce(id, new JsonObject());
                return "取り込み済みです (渡した DB は見ていません)";
        }
        // 招待を消す。これでメンバーは 0 人のまま、取り込みの間は誰も店に書かない
        shops.Control.Tx((c, tx) =>
        {
            if (Members(c, tx, id) > 0) throw new ImportException("店にメンバーが居ます (取り込めるのは、作ったまま誰も入っていない店だけです)");
            var deleted = c.Execute("DELETE FROM invite WHERE shopId = @id", new { id }, tx);
            Admins.Audit(c, tx, id, null, "shop.import.invites", new JsonObject { ["deleted"] = deleted });
        });
        output.WriteLine("店の招待を消しました (済んだら app. で owner の招待のリンクを出し直してください)");

        var work = Path.Combine(shops.Config.ShopsDir, id, "import-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
        if (Directory.Exists(work)) throw new ImportException("一時のフォルダがもうあります。流し直してください");
        var staged = Path.Combine(work, "products");
        Directory.CreateDirectory(Path.Combine(work, "db"));
        Directory.CreateDirectory(staged);
        try
        {
            var copy = Path.Combine(work, "db", "noren.db");
            CopyFile(dbPath, copy);
            if (Lstat(dbPath + "-wal") is not null) CopyFile(dbPath + "-wal", copy + "-wal");
            var old = Read(copy, failed);
            var files = CopyProducts(productsDir, old.Products, staged);
            if (!Write(shop, old, staged))
            {
                AuditOnce(id, new JsonObject());
                return "取り込み済みです (同時に流れた取り込みが先に書きました)";
            }
            var counts = new { products = old.Products.Count, variants = old.Variants.Count, orders = old.Purchases.Count, items = old.Items.Count, files };
            AuditOnce(id, new JsonObject { ["products"] = counts.products, ["variants"] = counts.variants, ["orders"] = counts.orders, ["items"] = counts.items, ["files"] = counts.files });
            return $"取り込みました: 商品 {counts.products}・種類 {counts.variants}・注文 {counts.orders}・明細 {counts.items}・ファイル {counts.files}。owner の招待のリンクを app. で出してください";
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                output.WriteLine($"一時のフォルダ {work} を消せませんでした (手で消してください): {e.Message}");
            }
        }
    }

    /// <summary>shop.import が無ければ書く (やり直しでも 1 つ)</summary>
    void AuditOnce(string id, JsonObject detail) => shops.Control.Tx((c, tx) =>
    {
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM audit WHERE shopId = @id AND action = 'shop.import'", Sql.Args(new { id }), tx) == 0)
            Admins.Audit(c, tx, id, null, "shop.import", detail);
    });

    /// <summary>
    /// 店の DB の 1 つの書くトランザクション (BEGIN IMMEDIATE。同時に流れた取り込みもここで 1 つずつ) で、まだ空なら行と設定を書き、
    /// 店の products/ を写したものに置き換える。店の products/ に触れるのはここだけ (commit のあとは消さない)。もう空でなければ何も書かずに false
    /// </summary>
    static bool Write(ShopContext shop, Snapshot old, string staged) => shop.Db.Tx((c, tx) =>
    {
        if (Rows(c, tx) > 0) return false;
        foreach (var p in old.Products)
        {
            c.Execute(
                """
                INSERT INTO product (slug, kind, name, price, listPrice, description, windowsOnly, payOnSite, active, sortOrder, createdAt, updatedAt)
                VALUES (@Slug, @Kind, @Name, @Price, @ListPrice, @Description, @WindowsOnly, @PayOnSite, @Active, @SortOrder, @CreatedAt, @UpdatedAt)
                """, p, tx);
        }
        foreach (var v in old.Variants)
            c.Execute("INSERT INTO variant (id, productSlug, name, sortOrder) VALUES (@Id, @ProductSlug, @Name, @SortOrder)", v, tx);
        foreach (var o in old.Purchases)
        {
            c.Execute(
                """
                INSERT INTO purchase (id, token, code, channel, method, status, sessionId, email, name, amount, createdAt, paidAt, expiresAt, mailedAt, handedAt, handedBy)
                VALUES (@Id, @Token, @Code, @Channel, @Method, @Status, @SessionId, @Email, @Name, @Amount, @CreatedAt, @PaidAt, @ExpiresAt, @MailedAt, @HandedAt, @HandedBy)
                """, o, tx);
        }
        foreach (var i in old.Items)
        {
            c.Execute(
                """
                INSERT INTO purchase_item (id, purchaseId, productSlug, productName, kind, variantId, variantName, price, count)
                VALUES (@Id, @PurchaseId, @ProductSlug, @ProductName, @Kind, @VariantId, @VariantName, @Price, @Count)
                """, i, tx);
        }
        Settings.WriteIn(c, tx, old.Settings);
        if (Directory.Exists(shop.ProductsDir)) Directory.Delete(shop.ProductsDir, recursive: true);
        Directory.Move(staged, shop.ProductsDir);
        return true;
    });

    // ---- 古い DB を読む -----------------------------------------------------------------

    sealed record Snapshot(List<ProductRow> Products, List<VariantRow> Variants, List<PurchaseRow> Purchases, List<ItemRow> Items, List<(string Key, string Value)> Settings);

    sealed record ProductRow(string Slug, string Kind, string Name, long Price, long? ListPrice, string Description, long WindowsOnly, long PayOnSite, long Active, long SortOrder, long CreatedAt, long UpdatedAt);

    sealed record VariantRow(long Id, string ProductSlug, string Name, long SortOrder);

    sealed record PurchaseRow(long Id, string Token, string Code, string Channel, string Method, string Status, string? SessionId, string? Email, string? Name, long Amount, long CreatedAt, long? PaidAt, long? ExpiresAt, long? MailedAt, long? HandedAt, string? HandedBy);

    sealed record ItemRow(long Id, long PurchaseId, string ProductSlug, string ProductName, string Kind, long? VariantId, string? VariantName, long Price, long Count);

    /// <summary>写しを開き、確かめて版 1 の列だけを読む。行は読むだけ (写しに WAL を畳むのは SQLite)</summary>
    static Snapshot Read(string copy, IReadOnlySet<string> failed)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = copy, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString();
        using var c = new SqliteConnection(cs);
        c.Open();
        c.Execute("PRAGMA trusted_schema = OFF");
        if (c.ExecuteScalar<long>("PRAGMA user_version") > Migrations.Shop.Count) throw new ImportException("DB の版が今のアプリより新しい");
        if (c.ExecuteScalar<string?>("PRAGMA integrity_check") != "ok") throw new ImportException("DB が壊れています (integrity_check)");
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_schema WHERE type IN ('trigger', 'view')") > 0) throw new ImportException("DB にトリガーかビューがあります");
        foreach (var t in Tables)
        {
            if (c.ExecuteScalar<string?>("SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = @t", Sql.Args(new { t })) is not { } sql
                || sql.TrimStart().StartsWith("CREATE VIRTUAL", StringComparison.OrdinalIgnoreCase))
                throw new ImportException($"{t} が普通の表ではありません");
        }
        var now = Clock.Now();

        var products = Select(c, "product", ["slug", "kind", "name", "price", "listPrice", "description", "windowsOnly", "payOnSite", "active", "sortOrder", "createdAt", "updatedAt"], r =>
        {
            var p = new ProductRow(r.Text(0), r.Text(1), r.Text(2), r.Int(3), r.IntOrNull(4), r.Text(5), r.Int(6), r.Int(7), r.Int(8), r.Int(9), r.Int(10), r.Int(11));
            r.Check(Catalog.Slug().IsMatch(p.Slug), "slug の形");
            r.Check(Kind.IsKind(p.Kind), "種類");
            r.Check(p.Price >= 0 && p.ListPrice is null or >= 0, "値段");
            r.Check(p.WindowsOnly is 0 or 1 && p.PayOnSite is 0 or 1 && p.Active is 0 or 1, "0 か 1 の列");
            r.Check(p.CreatedAt <= now, "createdAt");
            return p;
        });
        var variants = Select(c, "variant", ["id", "productSlug", "name", "sortOrder"], r =>
        {
            var v = new VariantRow(r.Int(0), r.Text(1), r.Text(2), r.Int(3));
            r.Check(Catalog.Slug().IsMatch(v.ProductSlug), "商品の slug の形");
            return v;
        });
        var purchases = Select(c, "purchase", ["id", "token", "code", "channel", "method", "status", "sessionId", "email", "name", "amount", "createdAt", "paidAt", "expiresAt", "mailedAt", "handedAt", "handedBy"], r =>
        {
            var o = new PurchaseRow(r.Int(0), r.Text(1), r.Text(2), r.Text(3), r.Text(4), r.Text(5), r.TextOrNull(6), r.TextOrNull(7), r.TextOrNull(8), r.Int(9), r.Int(10),
                r.IntOrNull(11), r.IntOrNull(12), r.IntOrNull(13), r.IntOrNull(14), r.TextOrNull(15));
            r.Check(TokenShape().IsMatch(o.Token), "token の形");
            r.Check(OrderCode.Pattern().IsMatch(o.Code), "code の形");
            r.Check(o.Channel is Channel.Online or Channel.Counter, "channel");
            r.Check(o.Method.Length is > 0 and <= 64, "method");
            r.Check(Statuses.Contains(o.Status), "状態");
            r.Check(o.Amount >= 0, "金額");
            r.Check(o.CreatedAt <= now, "createdAt");
            return o;
        });
        var items = Select(c, "purchase_item", ["id", "purchaseId", "productSlug", "productName", "kind", "variantId", "variantName", "price", "count"], r =>
        {
            var i = new ItemRow(r.Int(0), r.Int(1), r.Text(2), r.Text(3), r.Text(4), r.IntOrNull(5), r.TextOrNull(6), r.Int(7), r.Int(8));
            r.Check(Catalog.Slug().IsMatch(i.ProductSlug), "商品の slug の形");
            r.Check(Kind.IsKind(i.Kind), "種類");
            r.Check(i.Price >= 0, "値段");
            r.Check(i.Count >= 1, "数");
            return i;
        });
        var raw = Select(c, "setting", ["key", "value"], r => (Key: r.Text(0), Value: r.Text(1)));

        var codes = purchases.Select(o => o.Code).ToHashSet(StringComparer.Ordinal);
        if (failed.FirstOrDefault(f => !codes.Contains(f)) is { } unknown) throw new ImportException($"--failed の {unknown} は DB の注文にありません");
        for (var n = 0; n < purchases.Count; n++)
        {
            var o = purchases[n];
            if (o.Status is not (Status.Open or Status.Pending)) continue;
            // 銀行振込 (expiresAt の無い online の pending) は Stripe の期限が分からない。ほかは期限から Webhook の送り直しの間が過ぎるまで払われうる
            var payable = (o.Channel == Channel.Online && o.Status == Status.Pending && o.ExpiresAt is null)
                || now <= (o.ExpiresAt ?? o.CreatedAt + SessionTtl) + RetryWindow;
            if (payable && !failed.Contains(o.Code))
                throw new ImportException($"払われうる注文があります: {o.Code} ({Status.Label(o.Status)})。終わるのを待つか、古いダッシュボードで終わったのを確かめて --failed で渡してください");
            purchases[n] = o with { Status = o.Status == Status.Open ? Status.Expired : Status.Failed };
        }

        List<(string, string)> settings;
        try
        {
            settings = Settings.Validate(Settings.FormOf(Settings.ShopOf(raw.ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal))));
        }
        catch (SettingsException e)
        {
            throw new ImportException($"設定が今の保存を通りません (古いアプリで直してください): {e.Message}");
        }
        return new Snapshot(products, variants, purchases, items, settings);
    }

    /// <summary>1 行を読む道具。型が違えば断る</summary>
    sealed class Row(SqliteDataReader r, string table, string[] cols)
    {
        object? Value(int i) => r.IsDBNull(i) ? null : r.GetValue(i);

        ImportException Wrong(int i) => new($"{table} の {cols[i]} の型が違います");

        public long Int(int i) => Value(i) is long v ? v : throw Wrong(i);

        public long? IntOrNull(int i) => Value(i) switch { null => null, long v => v, _ => throw Wrong(i) };

        public string Text(int i) => Value(i) is string v ? v : throw Wrong(i);

        public string? TextOrNull(int i) => Value(i) switch { null => null, string v => v, _ => throw Wrong(i) };

        public void Check(bool ok, string what)
        {
            if (!ok) throw new ImportException($"{table} の{what}が違う行があります");
        }
    }

    static List<T> Select<T>(SqliteConnection c, string table, string[] cols, Func<Row, T> read)
    {
        using var cmd = c.CreateCommand();
        // 表と列の名前はこのファイルの定数だけ
        cmd.CommandText = $"SELECT {string.Join(", ", cols.Select(col => $"\"{col}\""))} FROM \"{table}\"";
        using var r = cmd.ExecuteReader();
        var row = new Row(r, table, cols);
        var list = new List<T>();
        while (r.Read()) list.Add(read(row));
        return list;
    }

    // ---- ファイル --------------------------------------------------------------------

    /// <summary>
    /// DB にある商品の、古いアプリが出すファイルだけを写す (送るファイルは files/ の .uploading 以外、画像は images/ の NN.ext)。写した数
    /// </summary>
    static int CopyProducts(string productsDir, List<ProductRow> products, string staged)
    {
        if (Lstat(productsDir) is not { Dir: true }) throw new ImportException($"{productsDir} がフォルダではありません (シンボリックリンクも断ります)");
        var count = 0;
        foreach (var p in products)
        {
            var dir = Path.Combine(productsDir, p.Slug);
            if (Lstat(dir) is not { } st) continue;
            if (!st.Dir) throw new ImportException($"{dir} がフォルダではありません (シンボリックリンクも断ります)");
            var dest = Path.Combine(staged, p.Slug);
            if (p.Kind == Kind.Download)
            {
                count += CopyDir(Path.Combine(dir, "files"), Path.Combine(dest, "files"), name =>
                {
                    if (name.EndsWith(".uploading", StringComparison.Ordinal)) return false;
                    try
                    {
                        if (Products.SafeFileName(name) == name) return true;
                    }
                    catch (ProductException)
                    {
                    }
                    throw new ImportException($"送るファイルの名前が今のアプリで使えません: {p.Slug}/files/{name}");
                });
            }
            count += CopyDir(Path.Combine(dir, "images"), Path.Combine(dest, "images"), name => Products.ImageMime(name) is not null);
        }
        return count;
    }

    /// <summary>フォルダの中の、use が true の名前のファイルを写す。リンクはどれも断り、中のフォルダは古いアプリも使わないので飛ばす</summary>
    static int CopyDir(string src, string dest, Func<string, bool> use)
    {
        if (Lstat(src) is not { } st) return 0;
        if (!st.Dir) throw new ImportException($"{src} がフォルダではありません (シンボリックリンクも断ります)");
        var count = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(src).Order(StringComparer.Ordinal))
        {
            var e = Lstat(entry) ?? throw new ImportException($"{entry} が読む間に消えました");
            if (e.Link) throw new ImportException($"シンボリックリンクは断ります: {entry}");
            if (e.Dir || !use(Path.GetFileName(entry))) continue;
            Directory.CreateDirectory(dest);
            CopyFile(entry, Path.Combine(dest, Path.GetFileName(entry)));
            count++;
        }
        return count;
    }

    /// <summary>
    /// 読むファイルの決まり (これ 1 つ): リンクを辿らずに見て普通のファイルで nlink が 1 のものだけ、開いたものが同じファイル (dev・ino) なのを確かめて写す
    /// </summary>
    static void CopyFile(string src, string dest)
    {
        var before = Lstat(src) ?? throw new ImportException($"{src} がありません");
        if (!before.Regular || before.Nlink != 1) throw new ImportException($"普通のファイルでないか、リンクです: {src}");
        using var input = new FileStream(File.OpenHandle(src, FileMode.Open, FileAccess.Read), FileAccess.Read);
        var opened = Fstat(input.SafeFileHandle);
        if (!opened.Regular || opened.Nlink != 1 || !opened.SameFile(before)) throw new ImportException($"読む間に替わりました: {src}");
        using var copy = new FileStream(dest, FileMode.CreateNew, FileAccess.Write);
        input.CopyTo(copy);
    }

    // ---- statx (Linux。構造体の並びはどのアーキテクチャでも同じ) ---------------------

    internal sealed record FileStat(uint Mode, uint Nlink, ulong Ino, uint DevMajor, uint DevMinor)
    {
        public bool Regular => (Mode & 0xF000) == 0x8000;
        public bool Dir => (Mode & 0xF000) == 0x4000;
        public bool Link => (Mode & 0xF000) == 0xA000;
        public bool SameFile(FileStat o) => Ino == o.Ino && DevMajor == o.DevMajor && DevMinor == o.DevMinor;
    }

    const int AtFdCwd = -100;
    const int AtSymlinkNoFollow = 0x100;
    const int AtEmptyPath = 0x1000;
    const uint StatxBasicStats = 0x7ff;
    const int Enoent = 2;

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    static extern int StatX(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buf);

    static FileStat Parse(byte[] b) => new(
        BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(28)),
        BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(16)),
        BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(32)),
        BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(136)),
        BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(140)));

    /// <summary>リンクを辿らずに見る。無ければ null</summary>
    internal static FileStat? Lstat(string path)
    {
        var buf = new byte[256];
        if (StatX(AtFdCwd, path, AtSymlinkNoFollow, StatxBasicStats, buf) == 0) return Parse(buf);
        var errno = Marshal.GetLastPInvokeError();
        return errno == Enoent ? null : throw new ImportException($"{path} を見られません (errno {errno})");
    }

    static FileStat Fstat(SafeFileHandle handle)
    {
        var buf = new byte[256];
        var added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            if (StatX((int)handle.DangerousGetHandle(), "", AtEmptyPath, StatxBasicStats, buf) != 0)
                throw new ImportException($"開いたファイルを見られません (errno {Marshal.GetLastPInvokeError()})");
            return Parse(buf);
        }
        finally
        {
            if (added) handle.DangerousRelease();
        }
    }
}

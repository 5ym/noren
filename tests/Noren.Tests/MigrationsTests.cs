using Microsoft.Data.Sqlite;
using Noren.Data;

namespace Noren.Tests;

/// <summary>DB の版 (PRAGMA user_version) と、足りない版を流す仕組み (Data/Migrations.cs)。</summary>
public class MigrationsTests
{
    sealed class TempFile : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "noren-tests", Guid.NewGuid().ToString("N"));
        public string File => System.IO.Path.Combine(Dir, "noren.db");

        public TempFile() => Directory.CreateDirectory(Dir);

        public SqliteConnection Open()
        {
            var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = File, Pooling = false }.ToString());
            c.Open();
            return c;
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Dir, recursive: true);
            }
            catch (IOException)
            {
                // 一時フォルダなので、消せなくても困らない
            }
        }
    }

    static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    static List<string> Tables(SqliteConnection c) =>
        c.Query<Row>("SELECT name AS Name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name")
            .Select(r => r.Name).ToList();

    sealed class Row
    {
        public string Name { get; set; } = "";
    }

    [Test]
    public async Task 版3は古いログインの控えを消し_ハッシュの表を作る()
    {
        using var t = new TempFile();
        using (var c = t.Open())
        {
            Migrations.Run(c, Migrations.Shop.Take(2).ToList());
            Exec(c, "INSERT INTO session (id, subject, name, role, createdAt, expiresAt) VALUES ('raw-token', 'u', 'n', 'admin', 0, 9999999999999)");
        }
        _ = new Db(t.File);
        using var after = t.Open();
        await Assert.That(Migrations.Version(after)).IsEqualTo(Migrations.Shop.Count);
        await Assert.That(after.ExecuteScalar<long>("SELECT COUNT(*) FROM session")).IsEqualTo(0);
        await Assert.That(Tables(after)).Contains("login");
    }

    [Test]
    public async Task 空のファイルは最新の版になり_テーブルがそろう()
    {
        using var t = new TempFile();
        _ = new Db(t.File);
        using var c = t.Open();
        await Assert.That(Migrations.Version(c)).IsEqualTo(Migrations.Shop.Count);
        await Assert.That(Join.Of(Tables(c))).IsEqualTo("login,product,purchase,purchase_item,session,setting,variant");
    }

    [Test]
    public async Task 版を持たない今の形のDBは_データを残したまま版1になる()
    {
        using var t = new TempFile();
        // 版の仕組みより前のアプリが作った DB: 同じテーブルがあり、user_version は 0
        using (var c = t.Open())
        {
            Exec(c, Migrations.Shop[0].Sql);
            Exec(c, "INSERT INTO product (slug, name, price, createdAt, updatedAt) VALUES ('old', '前からある商品', 500, 1, 1)");
            Exec(c, "INSERT INTO setting (key, value) VALUES ('name', '前からある店')");
            await Assert.That(Migrations.Version(c)).IsEqualTo(0);
        }
        var db = new Db(t.File);
        using (var c = t.Open())
        {
            await Assert.That(Migrations.Version(c)).IsEqualTo(Migrations.Shop.Count);
        }
        await Assert.That(new Products(db, Path.Combine(t.Dir, "products")).Get("old")?.Name).IsEqualTo("前からある商品");
        await Assert.That(new Settings(db).Shop().Name).IsEqualTo("前からある店");
    }

    [Test]
    public async Task 二回開いても同じ()
    {
        using var t = new TempFile();
        var first = new Db(t.File);
        new Products(first, Path.Combine(t.Dir, "products")).Create("p", "商品", "100", null);
        var second = new Db(t.File);
        using var c = t.Open();
        await Assert.That(Migrations.Version(c)).IsEqualTo(Migrations.Shop.Count);
        await Assert.That(new Products(second, Path.Combine(t.Dir, "products")).Get("p")?.Name).IsEqualTo("商品");
    }

    [Test]
    public async Task 足りない版だけを古い順に流す()
    {
        using var t = new TempFile();
        Migrations.Step[] steps =
        [
            new("CREATE TABLE t (id INTEGER PRIMARY KEY);"),
            new("ALTER TABLE t ADD COLUMN a TEXT;"),
            new("ALTER TABLE t ADD COLUMN b TEXT;"),
        ];
        using var c = t.Open();
        Migrations.Run(c, steps[..1]);
        await Assert.That(Migrations.Version(c)).IsEqualTo(1);
        Exec(c, "INSERT INTO t (id) VALUES (1)");
        // 版 1 はもう流れているので、版 1 の CREATE TABLE (IF NOT EXISTS なし) を二度流すと落ちる。落ちないことで、流していないと分かる
        Migrations.Run(c, steps);
        await Assert.That(Migrations.Version(c)).IsEqualTo(3);
        await Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t WHERE a IS NULL AND b IS NULL")).IsEqualTo(1L);
        Migrations.Run(c, steps);
        await Assert.That(Migrations.Version(c)).IsEqualTo(3);
    }

    [Test]
    public async Task 途中の版で落ちたら_その版は戻り_版の番号は前のまま()
    {
        using var t = new TempFile();
        Migrations.Step[] steps =
        [
            new("CREATE TABLE t (id INTEGER PRIMARY KEY);"),
            new("ALTER TABLE t ADD COLUMN a TEXT; ALTER TABLE no_such_table ADD COLUMN b TEXT;"),
        ];
        using var c = t.Open();
        await Assert.That(() => Migrations.Run(c, steps)).Throws<SqliteException>();
        await Assert.That(Migrations.Version(c)).IsEqualTo(1);
        // 版 2 の前半 (a を足す) も戻っている
        await Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM pragma_table_info('t') WHERE name = 'a'")).IsEqualTo(0L);
        // 直した版 2 で開き直すと、版 2 から流れる
        Migrations.Run(c, [steps[0], new("ALTER TABLE t ADD COLUMN a TEXT;")]);
        await Assert.That(Migrations.Version(c)).IsEqualTo(2);
    }

    [Test]
    public async Task 足すだけの新しい版のDBは_前のアプリでもそのまま開ける()
    {
        using var t = new TempFile();
        Migrations.Step[] v1 = [new("CREATE TABLE t (id INTEGER PRIMARY KEY);")];
        Migrations.Step[] v2 = [.. v1, new("ALTER TABLE t ADD COLUMN a TEXT;")];
        using var c = t.Open();
        Migrations.Run(c, v2);
        await Assert.That(Migrations.MinReader(c)).IsEqualTo(0L);
        // 版 1 しか知らない前のアプリ (悪いリリースを戻したとき・入れ替えの間の古いプロセス)
        Migrations.Run(c, v1);
        await Assert.That(Migrations.Version(c)).IsEqualTo(2);
        // 新しい DB で、今の Db (版 1 まで) も開ける
        using (var d = t.Open())
        {
            Exec(d, "DROP TABLE t; PRAGMA user_version = 0;");
        }
        _ = new Db(t.File);
        using (var d = t.Open())
        {
            Exec(d, $"PRAGMA user_version = {Migrations.Shop.Count + 1};");
        }
        _ = new Db(t.File);
    }

    [Test]
    public async Task 足すだけで済まない版のあとは_前のアプリでは開かない()
    {
        using var t = new TempFile();
        Migrations.Step[] v1 = [new("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT);")];
        Migrations.Step[] v3 =
        [
            .. v1,
            new("CREATE TABLE u (id INTEGER PRIMARY KEY);"),
            new("ALTER TABLE t DROP COLUMN a;", Breaking: true),
        ];
        using var c = t.Open();
        Migrations.Run(c, v3);
        await Assert.That(Migrations.Version(c)).IsEqualTo(3);
        await Assert.That(Migrations.MinReader(c)).IsEqualTo(3L);
        await Assert.That(() => Migrations.Run(c, v1)).Throws<InvalidOperationException>();
        await Assert.That(() => Migrations.Run(c, v3[..2])).Throws<InvalidOperationException>();
        // 版 3 を知るアプリと、その後に足すだけの版を足したアプリは開ける
        Migrations.Run(c, v3);
        Migrations.Run(c, [.. v3, new("CREATE TABLE w (id INTEGER PRIMARY KEY);")]);
        await Assert.That(Migrations.Version(c)).IsEqualTo(4);
        await Assert.That(Migrations.MinReader(c)).IsEqualTo(3L);
    }

    [Test]
    public async Task 二つのプロセスが同時に開いても_版は一度だけ流れる()
    {
        using var t = new TempFile();
        // 版 2 は二度流すと落ちる (同じ列を二度足す)。同時に開いた両方が通れば、版 2 は一度だけ流れている
        Migrations.Step[] steps =
        [
            new("CREATE TABLE IF NOT EXISTS t (id INTEGER PRIMARY KEY);"),
            new("ALTER TABLE t ADD COLUMN a TEXT;"),
        ];
        var runs = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = t.File,
                Pooling = false,
                DefaultTimeout = 30,
            }.ToString());
            c.Open();
            Migrations.Run(c, steps);
        }));
        await Task.WhenAll(runs);
        using var check = t.Open();
        await Assert.That(Migrations.Version(check)).IsEqualTo(2);
    }
}

using Microsoft.Data.Sqlite;

namespace Noren.Data;

/// <summary>
/// SQLite の DB (DB_PATH、既定 data/noren.db)。
/// 接続は使うたびに開いて閉じる (Microsoft.Data.Sqlite が裏で使い回す)。
/// </summary>
public sealed class Db
{
    /// <summary>
    /// 版 1 のテーブルの形 (版を持つ前の DB と同じ)。<see cref="Migrations.Shop"/> の最初の版で、書き換えない。
    /// </summary>
    internal const string Ddl = """
        -- 売り物。ダウンロード商品のファイルと画像の実体は PRODUCTS_DIR/<slug>/ にある
        CREATE TABLE IF NOT EXISTS product (
          slug TEXT PRIMARY KEY,
          kind TEXT NOT NULL DEFAULT 'download',
          name TEXT NOT NULL,
          price INTEGER NOT NULL,
          listPrice INTEGER,
          description TEXT NOT NULL DEFAULT '',
          windowsOnly INTEGER NOT NULL DEFAULT 0,
          payOnSite INTEGER NOT NULL DEFAULT 0,
          active INTEGER NOT NULL DEFAULT 1,
          sortOrder INTEGER NOT NULL DEFAULT 0,
          createdAt INTEGER NOT NULL,
          updatedAt INTEGER NOT NULL
        );

        -- 商品の種類(サイズ・色・大人/子ども など)。価格は商品単位
        CREATE TABLE IF NOT EXISTS variant (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          productSlug TEXT NOT NULL REFERENCES product(slug) ON DELETE CASCADE,
          name TEXT NOT NULL,
          sortOrder INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS variant_product ON variant(productSlug, sortOrder, id);

        -- 注文 1 件が 1 行。sessionId の UNIQUE が Webhook の重複配信(Stripe は成功するまで
        -- 何度でも送ってくる)を 1 回の納品に畳む。token は客に送るリンクの鍵、code は QR の番号
        CREATE TABLE IF NOT EXISTS purchase (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          token TEXT NOT NULL UNIQUE,
          code TEXT NOT NULL UNIQUE,
          channel TEXT NOT NULL,
          method TEXT NOT NULL,
          status TEXT NOT NULL,
          sessionId TEXT UNIQUE,
          email TEXT,
          name TEXT,
          amount INTEGER NOT NULL,
          createdAt INTEGER NOT NULL,
          paidAt INTEGER,
          expiresAt INTEGER,
          mailedAt INTEGER,
          handedAt INTEGER,
          handedBy TEXT
        );
        CREATE INDEX IF NOT EXISTS purchase_status ON purchase(status, createdAt);

        -- 注文の明細。商品名・種類名は注文したときのものを写す(商品を消しても履歴は読める)
        CREATE TABLE IF NOT EXISTS purchase_item (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          purchaseId INTEGER NOT NULL REFERENCES purchase(id) ON DELETE CASCADE,
          productSlug TEXT NOT NULL,
          productName TEXT NOT NULL,
          kind TEXT NOT NULL,
          variantId INTEGER,
          variantName TEXT,
          price INTEGER NOT NULL,
          count INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS purchase_item_purchase ON purchase_item(purchaseId);

        -- 管理者・スタッフのログインの控え。DB に持つので「この端末だけ切る」ができる
        CREATE TABLE IF NOT EXISTS session (
          id TEXT PRIMARY KEY,
          subject TEXT NOT NULL,
          name TEXT NOT NULL,
          role TEXT NOT NULL,
          createdAt INTEGER NOT NULL,
          expiresAt INTEGER NOT NULL
        );

        -- 店の情報(管理画面の「お店の設定」)。値は文字列か JSON
        CREATE TABLE IF NOT EXISTS setting (
          key TEXT PRIMARY KEY,
          value TEXT NOT NULL
        );
        """;

    readonly string connectionString;

    /// <param name="steps">流す版の並び。無ければ店の DB (<see cref="Migrations.Shop"/>)</param>
    public Db(string path, IReadOnlyList<Migrations.Step>? steps = null)
    {
        // 接続を使うたびに開いて閉じるので、:memory: (接続ごとに別の DB になる) は使えない。いつもファイル
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            // 入れ替えの数秒間、古いプロセスと新しいプロセスが同じファイルを開くことがある。
            // 書くのは 1 つずつ順番を待つ (SQLITE_BUSY で落とさず、この秒数まで待つ)
            DefaultTimeout = 5,
            Pooling = true,
        }.ToString();
        using var c = Open();
        using (var wal = c.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode = WAL;";
            wal.ExecuteNonQuery();
        }
        Migrations.Run(c, steps ?? Migrations.Shop);
    }

    /// <summary>環境変数 DB_PATH (既定 data/noren.db) の DB。</summary>
    public static Db FromEnvironment() => new(Env.Get("DB_PATH") ?? "data/noren.db");

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(connectionString);
        c.Open();
        return c;
    }

    /// <summary>1 つのトランザクションで流す。例外なら戻す。</summary>
    public T Tx<T>(Func<SqliteConnection, SqliteTransaction, T> run)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var result = run(c, tx);
        tx.Commit();
        return result;
    }

    public void Tx(Action<SqliteConnection, SqliteTransaction> run) => Tx<int>((c, tx) =>
    {
        run(c, tx);
        return 0;
    });
}

/// <summary>いまの時刻 (ms)。DB の時刻は全部 UNIX ミリ秒。テストは差し替えられる。</summary>
public static class Clock
{
    public static Func<long> Now { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

/// <summary>環境変数。毎回読む (テストが差し替えられるように)。空文字は無いものとして扱う。</summary>
public static class Env
{
    public static string? Get(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(v) ? null : v;
    }
}

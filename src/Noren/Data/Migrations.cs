using Microsoft.Data.Sqlite;

namespace Noren.Data;

/// <summary>
/// DB の形の版。SQLite のファイルの見出しにある <c>PRAGMA user_version</c> に今の版を持ち、
/// 足りない版の変更を、ファイルを開いたときに古い順に 1 つずつ流す (docs/saas.md の 1「テーブルの形の変更」)。
///
/// 変更を足すときは <see cref="Shop"/> の末尾に足す。前の版は書き換えない (もう流れたファイルには二度と流れないため)。
/// 版 1 は今までの <c>CREATE TABLE IF NOT EXISTS</c> そのもの。版を持たない今の DB (user_version が 0) は、
/// 版 1 を流しても何も変わらず、版 1 になるだけ。
///
/// 変更は「足すだけ」(表・列・索引を足す) を基本にする。足すだけなら、前のアプリも新しい版のファイルをそのまま読めるので、
/// 悪いリリースを前の版に戻せ、入れ替えの数秒間に古いプロセスが開いても困らない。
/// 足すだけで済まない変更 (列を消す・意味を変える) は <see cref="Step.Breaking"/> にする。そのファイルを読めるアプリの版の下限
/// (minReader) がその版に上がり、それより古いアプリは開かずに止まる。
/// </summary>
public static class Migrations
{
    /// <summary>版 1 つ分の変更。</summary>
    /// <param name="Sql">流す SQL。</param>
    /// <param name="Breaking">足すだけで済まない変更。これより古いアプリには、このファイルを開かせない。</param>
    public sealed record Step(string Sql, bool Breaking = false);

    /// <summary>店の DB (noren.db) の変更。i 番目 (0 から) が版 i + 1。</summary>
    public static readonly IReadOnlyList<Step> Shop =
    [
        new(Db.Ddl),
        // 版 2: 返金と不審請求 (docs/saas.md の 5)。イベントは Session ID を持たないので PaymentIntent で注文を引く。
        // checkoutNonce は Session ID を書く前に落ちた注文を Webhook で拾うときの取り違えよけ
        new("""
            ALTER TABLE purchase ADD COLUMN paymentIntentId TEXT;
            ALTER TABLE purchase ADD COLUMN checkoutNonce TEXT;
            ALTER TABLE purchase ADD COLUMN refundedAmount INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE purchase ADD COLUMN dispute TEXT;
            CREATE INDEX purchase_payment_intent ON purchase(paymentIntentId);
            """),
    ];

    /// <summary>minReader を持つ表。足すだけで済まない版を流したときにだけ作る (無ければ下限は 0)。</summary>
    const string MetaTable = "_noren_schema";

    /// <summary>ファイルの版を読む。</summary>
    public static long Version(SqliteConnection c, SqliteTransaction? tx = null) => Pragma(c, tx, "PRAGMA user_version;");

    /// <summary>このファイルを読めるアプリの版の下限。</summary>
    public static long MinReader(SqliteConnection c, SqliteTransaction? tx = null)
    {
        if (Pragma(c, tx, $"SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '{MetaTable}';") == 0) return 0;
        return Pragma(c, tx, $"SELECT coalesce(max(minReader), 0) FROM {MetaTable};");
    }

    static long Pragma(SqliteConnection c, SqliteTransaction? tx, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    static void Exec(SqliteConnection c, SqliteTransaction tx, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 足りない版を流して、最新の版にする。版ごとに 1 つのトランザクションで、途中で落ちたらその版は戻り、
    /// 版の番号も前のまま残る (次に開いたときにその版から流し直す)。
    /// 入れ替えの数秒間、古いプロセスと新しいプロセスが同じファイルを開くことがあるので、
    /// 書く前に <c>BEGIN IMMEDIATE</c> で書く権利を取ってから版を読み直す (先に流した側の版を二度流さない)。
    /// ファイルの版がこのアプリより新しいときは何も流さず、読めるか (minReader) だけを確かめる。
    /// </summary>
    /// <exception cref="InvalidOperationException">このアプリでは読めない新しい形のファイル (minReader がこのアプリの版より上)。</exception>
    public static void Run(SqliteConnection c, IReadOnlyList<Step> steps)
    {
        var latest = steps.Count;
        if (Version(c) > latest)
        {
            EnsureReadable(c, null, latest);
            return;
        }
        while (true)
        {
            // Microsoft.Data.Sqlite の BeginTransaction() は BEGIN IMMEDIATE (書く権利を先に取る)
            using var tx = c.BeginTransaction();
            var current = Version(c, tx);
            if (current > latest)
            {
                EnsureReadable(c, tx, latest);
                return;
            }
            if (current == latest) return;
            var step = steps[(int)current];
            var next = current + 1;
            Exec(c, tx, step.Sql);
            if (step.Breaking)
            {
                Exec(c, tx, $"CREATE TABLE IF NOT EXISTS {MetaTable} (minReader INTEGER NOT NULL);");
                Exec(c, tx, $"DELETE FROM {MetaTable};");
                // 自分で数えた long なので外の値は入らない
                Exec(c, tx, $"INSERT INTO {MetaTable} (minReader) VALUES ({next});");
            }
            // PRAGMA は引数を取れないので、数をそのまま書く
            Exec(c, tx, $"PRAGMA user_version = {next};");
            tx.Commit();
        }
    }

    // 古いアプリが、足すだけで済まない変更のあとのファイルに書くと、知らない形に書いて壊すことがある。起動のときに止める
    static void EnsureReadable(SqliteConnection c, SqliteTransaction? tx, int latest)
    {
        var min = MinReader(c, tx);
        if (min > latest)
            throw new InvalidOperationException(
                $"DB の版 ({Version(c, tx)}) は、版 {min} 以上のアプリでしか開けません (このアプリは版 {latest})。新しい版のアプリで開いてください");
    }
}

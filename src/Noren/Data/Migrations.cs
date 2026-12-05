using Microsoft.Data.Sqlite;

namespace Noren.Data;

/// <summary>
/// DB の形の版。SQLite のファイルの見出しにある <c>PRAGMA user_version</c> に今の版を持ち、
/// 足りない版の変更を、ファイルを開いたときに古い順に 1 つずつ流す (docs/saas.md の 1「テーブルの形の変更」)。
///
/// 変更を足すときは <see cref="Shop"/> の末尾に足す。前の版は書き換えない (もう流れたファイルには二度と流れないため)。
/// 版 1 は今までの <c>CREATE TABLE IF NOT EXISTS</c> そのもの。版を持たない今の DB (user_version が 0) は、
/// 版 1 を流しても何も変わらず、版 1 になるだけ。
/// </summary>
public static class Migrations
{
    /// <summary>店の DB (noren.db) の変更。i 番目 (0 から) が版 i + 1。</summary>
    public static readonly IReadOnlyList<string> Shop = [Db.Ddl];

    /// <summary>ファイルの版を読む。</summary>
    public static long Version(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>
    /// 足りない版を流して、最新の版にする。版ごとに 1 つのトランザクションで、途中で落ちたらその版は戻り、
    /// 版の番号も前のまま残る (次に開いたときにその版から流し直す)。
    /// 入れ替えの数秒間、古いプロセスと新しいプロセスが同じファイルを開くことがあるので、
    /// 書く前に <c>BEGIN IMMEDIATE</c> で書く権利を取ってから版を読み直す (先に流した側の版を二度流さない)。
    /// </summary>
    /// <exception cref="InvalidOperationException">ファイルの版がこのアプリの知る版より新しい (古いアプリで新しい DB を開いた)。</exception>
    public static void Run(SqliteConnection c, IReadOnlyList<string> steps)
    {
        var latest = steps.Count;
        if (Version(c) is var found && found > latest) throw TooNew(found, latest);
        while (true)
        {
            // Microsoft.Data.Sqlite の BeginTransaction() は BEGIN IMMEDIATE (書く権利を先に取る)
            using var tx = c.BeginTransaction();
            var current = Version(c);
            if (current > latest) throw TooNew(current, latest);
            if (current == latest) return;
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = steps[(int)current];
                cmd.ExecuteNonQuery();
            }
            using (var set = c.CreateCommand())
            {
                // PRAGMA は引数を取れないので、数をそのまま書く (自分で数えた long なので外の値は入らない)
                set.Transaction = tx;
                set.CommandText = $"PRAGMA user_version = {current + 1};";
                set.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    // 古いアプリが新しい版の DB に書くと、知らない列や制約を壊すことがある。起動のときに止める
    static InvalidOperationException TooNew(long found, int latest) =>
        new($"DB の版 ({found}) が、このアプリの知る版 ({latest}) より新しいです。新しい版のアプリで開いてください");
}

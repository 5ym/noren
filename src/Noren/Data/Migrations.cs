using Microsoft.Data.Sqlite;

namespace Noren.Data;

/// <summary>
/// DB の形の版。<c>PRAGMA user_version</c> に今の版を持ち、足りない版の変更をファイルを開いたときに古い順に流す。
/// 変更は <see cref="Shop"/> の末尾に足し、前の版は書き換えない (もう流れたファイルには二度と流れないため)。
/// 変え方の決まり (足すだけ・足すだけで済まないときは <see cref="Step.Breaking"/>) は docs/saas.md の「第 1 段」の決まり 1。
/// 版 1 は <c>CREATE TABLE IF NOT EXISTS</c> なので、版を持たない DB (user_version が 0) は何も変わらず版 1 になる。
/// </summary>
public static class Migrations
{
    /// <summary>版 1 つ分の変更。</summary>
    /// <param name="Sql">流す SQL。トランザクションの中で流れるので、<c>PRAGMA foreign_keys</c> のようにトランザクションの中で効かないものは書けない (要るときは外で流す手段を足す)。</param>
    /// <param name="Breaking">足すだけで済まない変更 (列を消す・意味を変える)。読めるアプリの版の下限 (minReader) がこの版に上がり、それより古いアプリは開かずに止まる。</param>
    public sealed record Step(string Sql, bool Breaking = false);

    /// <summary>店の DB (noren.db) の変更。i 番目 (0 から) が版 i + 1。</summary>
    public static readonly IReadOnlyList<Step> Shop =
    [
        new(Db.Ddl),
        // 版 2: 全額の返金 (docs/saas.md の「第 1 段」)。返金のイベントは Session ID を持たないので PaymentIntent で注文を引く。
        new("""
            ALTER TABLE purchase ADD COLUMN paymentIntentId TEXT;
            CREATE INDEX purchase_payment_intent ON purchase(paymentIntentId);
            """),
        // 版 3: ログインの控えをトークンのハッシュで持つ (docs/saas.md の「PR 5」)。古い session は使わない (みなログインし直す)
        new("""
            CREATE TABLE login (
              tokenHash TEXT PRIMARY KEY,
              subject TEXT NOT NULL,
              name TEXT NOT NULL,
              role TEXT NOT NULL,
              createdAt INTEGER NOT NULL,
              expiresAt INTEGER NOT NULL
            );
            DELETE FROM session;
            """),
        // 版 4: 注文のときにログインしていた買う人 (docs/saas.md の「PR 7」)
        new("""
            ALTER TABLE purchase ADD COLUMN buyerKey TEXT;
            CREATE INDEX purchase_buyer ON purchase(buyerKey);
            """),
        // 版 5: Square の戻りを照らす 1 回きりの値のハッシュ (docs/saas.md の「PR 9」)
        new("ALTER TABLE purchase ADD COLUMN squareNonce TEXT;"),
        // 版 6: saas の決済の手数料 (docs/saas.md の「PR 13」。saas の Checkout の注文だけ)
        new("ALTER TABLE purchase ADD COLUMN feeAmount INTEGER;"),
    ];

    /// <summary>店をまたぐものの DB (control.db) の変更。docs/saas.md の「PR 6」。i 番目が版 i + 1。</summary>
    public static readonly IReadOnlyList<Step> Control =
    [
        new("""
            CREATE TABLE buyer (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              email TEXT NOT NULL UNIQUE,
              createdAt INTEGER NOT NULL
            );
            CREATE TABLE login_challenge (
              id TEXT PRIMARY KEY,
              email TEXT NOT NULL,
              bindHash TEXT NOT NULL UNIQUE,
              codeHash TEXT,
              linkHash TEXT UNIQUE,
              ip TEXT,
              failures INTEGER NOT NULL DEFAULT 0,
              createdAt INTEGER NOT NULL,
              expiresAt INTEGER NOT NULL
            );
            CREATE INDEX login_challenge_email ON login_challenge(email, createdAt);
            CREATE INDEX login_challenge_created ON login_challenge(createdAt);
            CREATE TABLE session (
              tokenHash TEXT PRIMARY KEY,
              kind TEXT NOT NULL,
              shopId TEXT NOT NULL,
              buyerId INTEGER REFERENCES buyer(id) ON DELETE CASCADE,
              createdAt INTEGER NOT NULL,
              expiresAt INTEGER NOT NULL
            );
            """),
        // 版 2: 買う人の OIDC (docs/saas.md の「PR 7」)。buyer を作り直してアドレスを無しにでき、店の DB に書く key とまとめ先を足す。
        // buyer を指す session を先に消すので、外部キーが効いたままでも buyer を消して入れ替えられる (控えはログインし直しになるだけ)
        new("""
            DROP TABLE session;
            CREATE TABLE buyer_new (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              key TEXT NOT NULL UNIQUE DEFAULT (lower(hex(randomblob(16)))),
              email TEXT UNIQUE,
              mergedInto INTEGER REFERENCES buyer(id),
              createdAt INTEGER NOT NULL
            );
            INSERT INTO buyer_new (id, email, createdAt) SELECT id, email, createdAt FROM buyer;
            DROP TABLE buyer;
            ALTER TABLE buyer_new RENAME TO buyer;
            CREATE TABLE session (
              tokenHash TEXT PRIMARY KEY,
              kind TEXT NOT NULL,
              shopId TEXT NOT NULL,
              buyerId INTEGER REFERENCES buyer(id) ON DELETE CASCADE,
              createdAt INTEGER NOT NULL,
              expiresAt INTEGER NOT NULL
            );
            CREATE TABLE buyer_identity (
              issuer TEXT NOT NULL,
              subject TEXT NOT NULL,
              buyerId INTEGER NOT NULL REFERENCES buyer(id),
              createdAt INTEGER NOT NULL,
              PRIMARY KEY (issuer, subject)
            );
            ALTER TABLE login_challenge ADD COLUMN linkBuyerId INTEGER;
            """),
        // 版 3: saas の店 (docs/saas.md の「PR 8」)。shop.slug が正式な slug、shop_slug は使った slug を全部持ち行を消さない
        new("""
            CREATE TABLE shop (
              id TEXT PRIMARY KEY,
              slug TEXT NOT NULL UNIQUE,
              createdAt INTEGER NOT NULL
            );
            CREATE TABLE shop_slug (
              slug TEXT PRIMARY KEY,
              shopId TEXT NOT NULL REFERENCES shop(id),
              createdAt INTEGER NOT NULL
            );
            """),
        // 版 4: 店の管理者 (docs/saas.md の「PR 10a」)。人は (provider, subject)、役は店ごとの member、auth から店へ渡す 1 回きりの引換券
        new("""
            CREATE TABLE admin_user (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              provider TEXT NOT NULL,
              subject TEXT NOT NULL,
              name TEXT NOT NULL,
              createdAt INTEGER NOT NULL,
              UNIQUE (provider, subject)
            );
            CREATE TABLE member (
              shopId TEXT NOT NULL REFERENCES shop(id),
              userId INTEGER NOT NULL REFERENCES admin_user(id),
              role TEXT NOT NULL,
              createdAt INTEGER NOT NULL,
              PRIMARY KEY (shopId, userId)
            );
            CREATE TABLE login_ticket (
              tokenHash TEXT PRIMARY KEY,
              kind TEXT NOT NULL,
              shopId TEXT NOT NULL,
              bindHash TEXT NOT NULL,
              userId INTEGER NOT NULL,
              expiresAt INTEGER NOT NULL
            );
            ALTER TABLE session ADD COLUMN userId INTEGER REFERENCES admin_user(id);
            """),
        // 版 5: saas の買う人の auth. (docs/saas.md の「PR 11a」)。確認の行に戻る店と bind、券と控えに出どころの auth の控え、初めての店の確認と渡した記録
        new("""
            ALTER TABLE login_challenge ADD COLUMN shopId TEXT;
            ALTER TABLE login_challenge ADD COLUMN handoffHash TEXT;
            ALTER TABLE login_ticket ADD COLUMN authHash TEXT;
            ALTER TABLE session ADD COLUMN authHash TEXT;
            CREATE INDEX session_auth ON session(authHash);
            CREATE TABLE buyer_consent (
              buyerId INTEGER NOT NULL REFERENCES buyer(id),
              shopId TEXT NOT NULL,
              createdAt INTEGER NOT NULL,
              PRIMARY KEY (buyerId, shopId)
            );
            CREATE TABLE provision_log (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              buyerId INTEGER NOT NULL,
              shopId TEXT NOT NULL,
              createdAt INTEGER NOT NULL
            );
            CREATE INDEX provision_log_created ON provision_log(createdAt);
            """),
        // 版 6: 店のメンバーの招待と操作の記録 (docs/saas.md の「PR 12a」)。招待の行の鍵はトークンのハッシュだけ (消した招待の鍵を使い回さない)
        new("""
            CREATE TABLE invite (
              tokenHash TEXT PRIMARY KEY,
              shopId TEXT NOT NULL REFERENCES shop(id),
              email TEXT NOT NULL,
              role TEXT NOT NULL,
              createdBy INTEGER NOT NULL,
              acceptedBy INTEGER REFERENCES admin_user(id),
              acceptedAt INTEGER,
              createdAt INTEGER NOT NULL,
              expiresAt INTEGER NOT NULL
            );
            CREATE INDEX invite_shop ON invite(shopId);
            CREATE TABLE audit (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              shopId TEXT,
              userId INTEGER,
              action TEXT NOT NULL,
              detail TEXT NOT NULL,
              createdAt INTEGER NOT NULL
            );
            ALTER TABLE login_ticket ADD COLUMN inviteHash TEXT;
            ALTER TABLE login_ticket ADD COLUMN email TEXT;
            """),
        // 版 7: 店の連結アカウント (docs/saas.md の「PR 13」)。行は消さない (古いアカウントのイベントからも店を引く)。今のアカウントは店の一番新しい行
        new("""
            CREATE TABLE stripe_account (
              id TEXT PRIMARY KEY,
              shopId TEXT NOT NULL REFERENCES shop(id),
              createdAt INTEGER NOT NULL
            );
            CREATE INDEX stripe_account_shop ON stripe_account(shopId, createdAt);
            """),
        // 版 8: 手数料の請求書を出し終えた (アカウント, 月) (docs/saas.md の「PR 15b」)。請求書と credit note は Stripe だけが持ち、ここは済んだ印だけ
        new("""
            CREATE TABLE fee_invoice (
              account TEXT NOT NULL,
              month TEXT NOT NULL,
              live INTEGER NOT NULL,
              doneAt INTEGER NOT NULL,
              PRIMARY KEY (account, month, live)
            );
            """),
        // 版 9: 店を止める印と、報告・問い合わせ (docs/saas.md の「PR 17a」)。報告の行は消さない
        new("""
            ALTER TABLE shop ADD COLUMN pausedAt INTEGER;
            CREATE TABLE report (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              shopId TEXT NOT NULL REFERENCES shop(id),
              email TEXT NOT NULL,
              kind TEXT NOT NULL,
              body TEXT NOT NULL,
              ip TEXT,
              createdAt INTEGER NOT NULL
            );
            CREATE INDEX report_email ON report(email, createdAt);
            CREATE INDEX report_ip ON report(ip, createdAt);
            CREATE INDEX report_created ON report(createdAt);
            """),
        // 版 10: 店の独自ドメイン (docs/saas.md の「PR 18」)。shop.domain は正式なドメイン (NULL ならサブドメイン)。
        // shop_domain は店とドメインの結び付きと持ち主の確認の TXT の値。Cloudflare の状態は写さない
        new("""
            ALTER TABLE shop ADD COLUMN domain TEXT;
            CREATE TABLE shop_domain (
              hostname TEXT PRIMARY KEY,
              shopId TEXT NOT NULL REFERENCES shop(id),
              token TEXT NOT NULL,
              createdAt INTEGER NOT NULL,
              verifiedAt INTEGER
            );
            CREATE INDEX shop_domain_shop ON shop_domain(shopId);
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
            // deferred: false で BEGIN IMMEDIATE (書く権利を先に取ってから版を読み直す)
            using var tx = c.BeginTransaction(deferred: false);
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

using System.Text.Json.Nodes;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Noren.Data;

/// <summary>
/// saas の店の管理者 (docs/saas.md の「PR 10a」「PR 12a」)。表は control の DB の admin_user・member・login_ticket・session・invite・audit。
/// 人は (provider, subject) で 1 人。役は店ごとの member にあり、控えには写さず毎回引く。
/// auth から店へは 60 秒・1 回きりの引換券で渡し、店は自分のクッキー (bind) のハッシュが合うときだけ控えを作る
/// </summary>
public sealed class Admins(Db control)
{
    /// <summary>引換券の寿命</summary>
    public static readonly TimeSpan TicketTtl = TimeSpan.FromSeconds(60);

    /// <summary>管理者の控えの寿命。作った時から数え、使っても延ばさない (docs/saas.md の「PR 12a」)</summary>
    public static readonly TimeSpan SessionTtl = TimeSpan.FromHours(12);

    /// <summary>管理者の控えの種類 (control の session.kind)</summary>
    public const string Kind = "admin";

    /// <summary>member の役。owner と admin は管理画面とスタッフ画面、staff はスタッフ画面だけ</summary>
    public static readonly IReadOnlySet<string> Roles = new HashSet<string>(StringComparer.Ordinal) { "owner", "admin", "staff" };

    /// <summary>画面に出す役の名前</summary>
    public static string RoleLabel(string role) => role switch
    {
        "owner" => "オーナー",
        "admin" => "管理者",
        _ => "スタッフ",
    };

    internal static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    /// <summary>IdP で確かめた人を作るか引き、表示名を今のものに書き替える。id を返す</summary>
    public long SignedIn(string provider, string subject, string name)
    {
        var now = Clock.Now();
        using var c = control.Open();
        return c.ExecuteScalar<long>(
            """
            INSERT INTO admin_user (provider, subject, name, createdAt) VALUES (@provider, @subject, @name, @now)
            ON CONFLICT (provider, subject) DO UPDATE SET name = excluded.name
            RETURNING id
            """, Sql.Args(new { provider, subject, name, now }));
    }

    /// <summary>店のメンバーにする (同じ人なら役を替える)。店の最初の owner (PR 12b) とテストが呼ぶ</summary>
    public void AddMember(string shopId, long userId, string role)
    {
        if (!Roles.Contains(role)) throw new ArgumentException($"役は owner・admin・staff です: {role}", nameof(role));
        using var c = control.Open();
        c.Execute(
            "INSERT INTO member (shopId, userId, role, createdAt) VALUES (@shopId, @userId, @role, @now) ON CONFLICT (shopId, userId) DO UPDATE SET role = excluded.role",
            new { shopId, userId, role, now = Clock.Now() });
    }

    /// <summary>店のメンバーから外す。役は毎回引くので、その人の控えはすぐ通らなくなる</summary>
    public void RemoveMember(string shopId, long userId) => control.Tx((c, tx) => RemoveIn(c, tx, shopId, userId));

    static void RemoveIn(SqliteConnection c, SqliteTransaction tx, string shopId, long userId)
    {
        c.Execute("DELETE FROM member WHERE shopId = @shopId AND userId = @userId", new { shopId, userId }, tx);
        c.Execute("DELETE FROM session WHERE kind = 'admin' AND shopId = @shopId AND userId = @userId", new { shopId, userId }, tx);
    }

    /// <summary>
    /// 引換券を作る。DB にはハッシュだけ。bindHash は店のクッキーのハッシュ。
    /// 招待から来たログインは、招待のトークンのハッシュと、IdP がそのアドレスを今も持つと言えるときのアドレスも持つ
    /// </summary>
    public string IssueTicket(string shopId, string bindHash, long userId, string? inviteHash = null, string? email = null)
    {
        var token = Rand.Token();
        var now = Clock.Now();
        control.Tx((c, tx) =>
        {
            c.Execute("DELETE FROM login_ticket WHERE expiresAt <= @now", new { now }, tx);
            c.Execute(
                "INSERT INTO login_ticket (tokenHash, kind, shopId, bindHash, userId, expiresAt, inviteHash, email) VALUES (@h, 'admin', @shopId, @bindHash, @userId, @expiresAt, @inviteHash, @email)",
                new { h = Sessions.Hash(token), shopId, bindHash, userId, expiresAt = now + (long)TicketTtl.TotalMilliseconds, inviteHash, email }, tx);
        });
        return token;
    }

    /// <summary>使った引換券の中身</summary>
    public sealed record Ticket(long UserId, string? InviteHash, string? Email);

    /// <summary>引換券を使い、人の id だけを返す (<see cref="RedeemTicket"/>)</summary>
    public long? Redeem(string? ticket, string shopId, string? bind) => RedeemTicket(ticket, shopId, bind)?.UserId;

    /// <summary>
    /// 引換券を使う。先に 1 本の DELETE … RETURNING で消してから確かめる (外れた券も二度と使えない)。
    /// 期限内・今の店・種類が admin・bind のクッキーのハッシュが合うときだけ中身を返す
    /// </summary>
    public Ticket? RedeemTicket(string? ticket, string shopId, string? bind)
    {
        if (string.IsNullOrEmpty(ticket)) return null;
        using var c = control.Open();
        var row = c.QuerySingleOrDefault<TicketRow>(
            "DELETE FROM login_ticket WHERE tokenHash = @h RETURNING kind AS Kind, shopId AS ShopId, bindHash AS BindHash, userId AS UserId, expiresAt AS ExpiresAt, inviteHash AS InviteHash, email AS Email",
            Sql.Args(new { h = Sessions.Hash(ticket) }));
        if (row is null || row.ExpiresAt <= Clock.Now() || row.Kind != Kind || row.ShopId != shopId) return null;
        if (string.IsNullOrEmpty(bind) || !FixedEquals(row.BindHash, Sessions.Hash(bind))) return null;
        return new Ticket(row.UserId, row.InviteHash, row.Email);
    }

    /// <summary>今の店のメンバーなら控えを作ってトークンを返す。メンバーでなければ null</summary>
    public string? CreateSession(string shopId, long userId) => control.Tx((c, tx) => SessionIn(c, tx, shopId, userId));

    static string? SessionIn(SqliteConnection c, SqliteTransaction tx, string shopId, long userId)
    {
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM member WHERE shopId = @shopId AND userId = @userId", Sql.Args(new { shopId, userId }), tx) == 0)
            return null;
        var token = Rand.Token();
        var now = Clock.Now();
        c.Execute("DELETE FROM session WHERE expiresAt <= @now", new { now }, tx);
        c.Execute(
            "INSERT INTO session (tokenHash, kind, shopId, userId, createdAt, expiresAt) VALUES (@h, 'admin', @shopId, @userId, @now, @expiresAt)",
            new { h = Sessions.Hash(token), shopId, userId, now, expiresAt = now + (long)SessionTtl.TotalMilliseconds }, tx);
        return token;
    }

    /// <summary>
    /// 控えを、トークンのハッシュ・今の店・種類 admin の 3 つで引く。役はいま member にあるもの (外されていれば null)。
    /// 作って 12 時間を過ぎた控えは通さない (上げる前に 7 日で作ったものも)。
    /// 画面の役は single と同じ 2 つにする (owner と admin は admin)。畳む前の owner は Owner
    /// </summary>
    public Session? Find(string? token, string shopId)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var now = Clock.Now();
        using var c = control.Open();
        return c.QuerySingleOrDefault<Session>(
            """
            SELECT u.provider || ':' || u.subject AS Subject, u.name AS Name, CASE m.role WHEN 'staff' THEN 'staff' ELSE 'admin' END AS Role, m.role = 'owner' AS Owner, s.expiresAt AS ExpiresAt FROM session s
            JOIN member m ON m.shopId = s.shopId AND m.userId = s.userId
            JOIN admin_user u ON u.id = s.userId
            WHERE s.tokenHash = @h AND s.kind = 'admin' AND s.shopId = @shopId AND s.expiresAt > @now AND s.createdAt > @oldest AND m.role IN ('owner', 'admin', 'staff')
            """, Sql.Args(new { h = Sessions.Hash(token), shopId, now, oldest = now - (long)SessionTtl.TotalMilliseconds }));
    }

    public void Destroy(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        using var c = control.Open();
        c.Execute("DELETE FROM session WHERE tokenHash = @h AND kind = 'admin'", new { h = Sessions.Hash(token) });
    }

    sealed class TicketRow
    {
        public string Kind { get; set; } = "";
        public string ShopId { get; set; } = "";
        public string BindHash { get; set; } = "";
        public long UserId { get; set; }
        public long ExpiresAt { get; set; }
        public string? InviteHash { get; set; }
        public string? Email { get; set; }
    }

    // ---- 招待・メンバーの画面・操作の記録 (docs/saas.md の「PR 12a」) ----

    /// <summary>招待のリンクの寿命</summary>
    public static readonly TimeSpan InviteTtl = TimeSpan.FromDays(7);

    /// <summary>メンバーの画面の書き込みの結果</summary>
    public enum Outcome
    {
        Done,
        /// <summary>今の人が今の店の owner でない・控えが切れた・行が今の店に無い。何も書かない</summary>
        Forbidden,
        /// <summary>owner が 0 人になる</summary>
        LastOwner,
        /// <summary>アドレスか役の形が違う</summary>
        Invalid,
    }

    public sealed class MemberRow
    {
        public long UserId { get; set; }
        public string Name { get; set; } = "";
        public string Provider { get; set; } = "";
        public string Role { get; set; } = "";
    }

    public sealed class InviteRow
    {
        public string TokenHash { get; set; } = "";
        public string Email { get; set; } = "";
        public string Role { get; set; } = "";
        public long? AcceptedBy { get; set; }
        public string? AcceptedName { get; set; }
        public string? AcceptedProvider { get; set; }
        public long ExpiresAt { get; set; }
    }

    /// <summary>
    /// 照合の番号。店と人で 1 つに決まる 6 桁 (&lt;店の id&gt;:&lt;人の id&gt; の SHA-256 の先頭から)。
    /// owner は承認待ちの行の番号と本人が言う番号が合うときだけ承認する
    /// </summary>
    public static string Code(string shopId, long userId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{shopId}:{userId}"));
        return (BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 最初の owner の招待を作る (呼ぶ側のトランザクションの中で。プラットフォームの管理者が店を作るとき。docs/saas.md の「PR 12b」)。
    /// 役は owner で宛先は空 (店の owner が作る招待は Normalize を通るアドレスしか持たないので、空はこの招待だけ)。リンクのトークンを返す
    /// </summary>
    internal static string FirstOwnerInviteIn(SqliteConnection c, SqliteTransaction tx, string shopId, long createdBy)
    {
        var token = Rand.Token();
        var now = Clock.Now();
        c.Execute(
            "INSERT INTO invite (tokenHash, shopId, email, role, createdBy, createdAt, expiresAt) VALUES (@h, @shopId, '', 'owner', @createdBy, @now, @expiresAt)",
            new { h = Sessions.Hash(token), shopId, createdBy, now, expiresAt = now + (long)InviteTtl.TotalMilliseconds }, tx);
        return token;
    }

    /// <summary>今の店のメンバーと招待 (期限切れも、取り消せるよう返す)</summary>
    public (List<MemberRow> Members, List<InviteRow> Invites) Roster(string shopId)
    {
        using var c = control.Open();
        var members = c.Query<MemberRow>(
            "SELECT m.userId AS UserId, u.name AS Name, u.provider AS Provider, m.role AS Role FROM member m JOIN admin_user u ON u.id = m.userId WHERE m.shopId = @shopId ORDER BY m.createdAt, m.userId",
            Sql.Args(new { shopId }));
        var invites = c.Query<InviteRow>(
            """
            SELECT i.tokenHash AS TokenHash, i.email AS Email, i.role AS Role, i.acceptedBy AS AcceptedBy, u.name AS AcceptedName, u.provider AS AcceptedProvider, i.expiresAt AS ExpiresAt
            FROM invite i LEFT JOIN admin_user u ON u.id = i.acceptedBy WHERE i.shopId = @shopId ORDER BY i.createdAt
            """, Sql.Args(new { shopId }));
        return (members, invites);
    }

    /// <summary>今の店の生きている招待 (期限内。承認待ちでもよい)。招待の確認の画面と auth の /start が使う</summary>
    public InviteRow? LiveInvite(string? token, string shopId)
    {
        if (string.IsNullOrEmpty(token)) return null;
        using var c = control.Open();
        return c.QuerySingleOrDefault<InviteRow>(
            "SELECT tokenHash AS TokenHash, email AS Email, role AS Role, acceptedBy AS AcceptedBy, expiresAt AS ExpiresAt FROM invite WHERE tokenHash = @h AND shopId = @shopId AND expiresAt > @now",
            Sql.Args(new { h = Sessions.Hash(token), shopId, now = Clock.Now() }));
    }

    /// <summary>
    /// 書き込みと同じトランザクションの中で、控えの人が今の店の owner かを確かめる (門番の読みのあとに降ろされた owner を通さない)。
    /// owner なら人の id
    /// </summary>
    internal static long? OwnerIn(SqliteConnection c, SqliteTransaction tx, string? token, string shopId)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var now = Clock.Now();
        return c.ExecuteScalar<long?>(
            """
            SELECT s.userId FROM session s JOIN member m ON m.shopId = s.shopId AND m.userId = s.userId
            WHERE s.tokenHash = @h AND s.kind = 'admin' AND s.shopId = @shopId AND s.expiresAt > @now AND s.createdAt > @oldest AND m.role = 'owner'
            """, Sql.Args(new { h = Sessions.Hash(token), shopId, now, oldest = now - (long)SessionTtl.TotalMilliseconds }), tx);
    }

    internal static void Audit(SqliteConnection c, SqliteTransaction tx, string shopId, long? userId, string action, JsonObject detail) =>
        c.Execute("INSERT INTO audit (shopId, userId, action, detail, createdAt) VALUES (@shopId, @userId, @action, @detail, @now)",
            new { shopId, userId, action, detail = detail.ToJsonString(), now = Clock.Now() }, tx);

    /// <summary>owner の操作を 1 つのトランザクションで。owner でなければ何も書かずに Forbidden</summary>
    Outcome AsOwner(string? token, string shopId, Func<SqliteConnection, SqliteTransaction, long, Outcome> run) =>
        control.Tx((c, tx) => OwnerIn(c, tx, token, shopId) is { } me ? run(c, tx, me) : Outcome.Forbidden);

    /// <summary>
    /// プラットフォームが作った連結アカウントを店の今のアカウントにする (docs/saas.md の「PR 14」)。owner を書き込みと同じトランザクションで確かめる。
    /// 同じ id がもうこの店にあれば何も書かない (同じ鍵で 2 回押した)。別の店の id なら断る。
    /// replaces (画面を出したときの今のアカウント。無ければ null) が今のアカウントと違えば何も書かない (その間に別の人が替えた)
    /// </summary>
    public Outcome AddStripeAccount(string? session, string shopId, string accountId, string? replaces) => AsOwner(session, shopId, (c, tx, me) =>
    {
        if (c.ExecuteScalar<string?>("SELECT shopId FROM stripe_account WHERE id = @accountId", Sql.Args(new { accountId }), tx) is { } owner)
            return owner == shopId ? Outcome.Done : Outcome.Forbidden;
        var current = c.ExecuteScalar<string?>("SELECT id FROM stripe_account WHERE shopId = @shopId ORDER BY rowid DESC LIMIT 1", Sql.Args(new { shopId }), tx);
        if (current != replaces) return Outcome.Invalid;
        c.Execute("INSERT INTO stripe_account (id, shopId, createdAt) VALUES (@accountId, @shopId, @now)", new { accountId, shopId, now = Clock.Now() }, tx);
        Audit(c, tx, shopId, me, "stripe.account", new JsonObject { ["account"] = accountId });
        return Outcome.Done;
    });

    /// <summary>
    /// 取り込んだ注文を返金済みにする・支払い済みに戻す (docs/saas.md の「PR 19」)。owner を control の書くトランザクションの中で確かめ、
    /// その中で店の DB の行を替えて記録する。替える行が無ければ (取り込んだ注文でない・状態が違う) Invalid
    /// </summary>
    public Outcome SetImportedRefunded(string? session, string shopId, Orders orders, string? code, bool refunded) => AsOwner(session, shopId, (c, tx, me) =>
    {
        if (string.IsNullOrEmpty(code) || !orders.SetImportedRefunded(code, refunded)) return Outcome.Invalid;
        Audit(c, tx, shopId, me, refunded ? "order.refund" : "order.unrefund", new JsonObject { ["code"] = code });
        return Outcome.Done;
    });

    /// <summary>Stripe の登録のリンクを渡したことを記録する (owner を確かめてから。owner でなければリンクを渡さない)</summary>
    public Outcome AuditStripeLink(string? session, string shopId, string accountId) => AsOwner(session, shopId, (c, tx, me) =>
    {
        Audit(c, tx, shopId, me, "stripe.link", new JsonObject { ["account"] = accountId });
        return Outcome.Done;
    });

    /// <summary>招待を作る。リンクのトークンを返す (DB にはハッシュだけ。7 日・1 回きり)</summary>
    public (Outcome Outcome, string? Token) CreateInvite(string? session, string shopId, string? email, string? role)
    {
        if (Buyers.Normalize(email) is not { } normalized || role is null || !Roles.Contains(role)) return (Outcome.Invalid, null);
        var token = Rand.Token();
        var outcome = AsOwner(session, shopId, (c, tx, me) =>
        {
            var now = Clock.Now();
            c.Execute(
                "INSERT INTO invite (tokenHash, shopId, email, role, createdBy, createdAt, expiresAt) VALUES (@h, @shopId, @email, @role, @me, @now, @expiresAt)",
                new { h = Sessions.Hash(token), shopId, email = normalized, role, me, now, expiresAt = now + (long)InviteTtl.TotalMilliseconds }, tx);
            Audit(c, tx, shopId, me, "invite.create", new JsonObject { ["email"] = normalized, ["role"] = role });
            return Outcome.Done;
        });
        return (outcome, outcome == Outcome.Done ? token : null);
    }

    /// <summary>招待を取り消す (期限切れも)</summary>
    public Outcome CancelInvite(string? session, string shopId, string? hash) => AsOwner(session, shopId, (c, tx, me) =>
    {
        var email = c.ExecuteScalar<string?>("DELETE FROM invite WHERE tokenHash = @hash AND shopId = @shopId RETURNING email", Sql.Args(new { hash, shopId }), tx);
        if (email is null) return Outcome.Forbidden;
        Audit(c, tx, shopId, me, "invite.cancel", new JsonObject { ["email"] = email });
        return Outcome.Done;
    });

    /// <summary>生きている承認待ちの招待を承認する。招待の役でメンバーにし (既にメンバーなら役を替えない)、招待を消す</summary>
    public Outcome ApproveInvite(string? session, string shopId, string? hash) => AsOwner(session, shopId, (c, tx, me) =>
    {
        var row = c.Query<InviteRow>(
            "DELETE FROM invite WHERE tokenHash = @hash AND shopId = @shopId AND acceptedBy IS NOT NULL AND expiresAt > @now RETURNING email AS Email, role AS Role, acceptedBy AS AcceptedBy",
            Sql.Args(new { hash, shopId, now = Clock.Now() }), tx).SingleOrDefault();
        if (row?.AcceptedBy is not { } user) return Outcome.Forbidden;
        Join(c, tx, shopId, user, row.Role);
        Audit(c, tx, shopId, me, "invite.approve", new JsonObject { ["email"] = row.Email, ["role"] = row.Role, ["userId"] = user, ["code"] = Code(shopId, user) });
        return Outcome.Done;
    });

    /// <summary>メンバーにする。既にメンバーなら役を替えない</summary>
    static void Join(SqliteConnection c, SqliteTransaction tx, string shopId, long userId, string role) =>
        c.Execute("INSERT INTO member (shopId, userId, role, createdAt) VALUES (@shopId, @userId, @role, @now) ON CONFLICT (shopId, userId) DO NOTHING",
            new { shopId, userId, role, now = Clock.Now() }, tx);

    static long Owners(SqliteConnection c, SqliteTransaction tx, string shopId) =>
        c.ExecuteScalar<long>("SELECT COUNT(*) FROM member WHERE shopId = @shopId AND role = 'owner'", Sql.Args(new { shopId }), tx);

    /// <summary>
    /// 役を替える。owner が 0 人になるものは断る。owner から降ろすときは、その店のまだ済んでいない招待を全部消す
    /// (降ろした owner が前からある招待で戻れないため)
    /// </summary>
    public Outcome SetRole(string? session, string shopId, long userId, string? role)
    {
        if (role is null || !Roles.Contains(role)) return Outcome.Invalid;
        return AsOwner(session, shopId, (c, tx, me) =>
        {
            var before = c.ExecuteScalar<string?>("SELECT role FROM member WHERE shopId = @shopId AND userId = @userId", Sql.Args(new { shopId, userId }), tx);
            if (before is null) return Outcome.Forbidden;
            if (before == role) return Outcome.Done;
            if (before == "owner" && Owners(c, tx, shopId) <= 1) return Outcome.LastOwner;
            c.Execute("UPDATE member SET role = @role WHERE shopId = @shopId AND userId = @userId", new { shopId, userId, role }, tx);
            if (before == "owner") c.Execute("DELETE FROM invite WHERE shopId = @shopId", new { shopId }, tx);
            Audit(c, tx, shopId, me, "member.role", new JsonObject { ["userId"] = userId, ["from"] = before, ["to"] = role });
            return Outcome.Done;
        });
    }

    /// <summary>メンバーから外す。owner が 0 人になるものは断る。その人のその店の控えと、その店のまだ済んでいない招待を全部消す</summary>
    public Outcome Remove(string? session, string shopId, long userId) => AsOwner(session, shopId, (c, tx, me) =>
    {
        var before = c.ExecuteScalar<string?>("SELECT role FROM member WHERE shopId = @shopId AND userId = @userId", Sql.Args(new { shopId, userId }), tx);
        if (before is null) return Outcome.Forbidden;
        if (before == "owner" && Owners(c, tx, shopId) <= 1) return Outcome.LastOwner;
        RemoveIn(c, tx, shopId, userId);
        c.Execute("DELETE FROM invite WHERE shopId = @shopId", new { shopId }, tx);
        Audit(c, tx, shopId, me, "member.remove", new JsonObject { ["userId"] = userId, ["role"] = before });
        return Outcome.Done;
    });

    /// <summary>券を店で使ったあと (/login/complete)。招待を受けるのと控えを作るのを 1 つのトランザクションで</summary>
    public sealed record Entry(string? Token, string? Code, bool InviteRefused);

    public Entry Enter(string shopId, Ticket ticket)
    {
        var user = ticket.UserId;
        return control.Tx((c, tx) =>
        {
            var now = Clock.Now();
            bool IsMember() => c.ExecuteScalar<long>("SELECT COUNT(*) FROM member WHERE shopId = @shopId AND userId = @user", Sql.Args(new { shopId, user }), tx) > 0;
            if (ticket.InviteHash is { } hash
                && c.Query<InviteRow>("SELECT email AS Email, role AS Role, acceptedBy AS AcceptedBy FROM invite WHERE tokenHash = @hash AND shopId = @shopId AND expiresAt > @now",
                    Sql.Args(new { hash, shopId, now }), tx).SingleOrDefault() is { } invite)
            {
                var sameAddress = ticket.Email is not null && ticket.Email == invite.Email;
                if (invite.Email.Length == 0)
                {
                    // 最初の owner の招待 (宛先が空。docs/saas.md の「PR 12b」)。店にまだ誰もいないときだけ、受けた人をすぐ owner にする
                    if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM member WHERE shopId = @shopId", Sql.Args(new { shopId }), tx) > 0)
                        return new Entry(null, null, true);
                    Join(c, tx, shopId, user, "owner");
                    c.Execute("DELETE FROM invite WHERE tokenHash = @hash", new { hash }, tx);
                    Audit(c, tx, shopId, user, "invite.join", new JsonObject { ["email"] = "", ["role"] = "owner" });
                }
                else if (IsMember())
                {
                    // 既にいる人は役を替えない。宛先の人なら招待を使い切る (宛先でない人が踏んでも招待は残る)
                    if (sameAddress) c.Execute("DELETE FROM invite WHERE tokenHash = @hash", new { hash }, tx);
                }
                else if (sameAddress)
                {
                    // IdP がそのアドレスを今も持つと言える人は、承認待ちでもすぐメンバー
                    Join(c, tx, shopId, user, invite.Role);
                    c.Execute("DELETE FROM invite WHERE tokenHash = @hash", new { hash }, tx);
                    Audit(c, tx, shopId, user, "invite.join", new JsonObject { ["email"] = invite.Email, ["role"] = invite.Role });
                }
                else if (invite.AcceptedBy is null)
                {
                    c.Execute("UPDATE invite SET acceptedBy = @user, acceptedAt = @now WHERE tokenHash = @hash", new { user, now, hash }, tx);
                }
                else if (invite.AcceptedBy != user)
                {
                    return new Entry(null, null, true);
                }
            }
            if (SessionIn(c, tx, shopId, user) is { } token) return new Entry(token, null, false);
            var pending = c.ExecuteScalar<long>("SELECT COUNT(*) FROM invite WHERE shopId = @shopId AND acceptedBy = @user AND expiresAt > @now", Sql.Args(new { shopId, user, now }), tx) > 0;
            return new Entry(null, pending ? Code(shopId, user) : null, false);
        });
    }
}

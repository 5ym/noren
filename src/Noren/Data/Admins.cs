using System.Security.Cryptography;
using System.Text;

namespace Noren.Data;

/// <summary>
/// saas の店の管理者 (docs/saas.md の「PR 10a」)。表は control の DB の admin_user・member・login_ticket・session。
/// 人は (provider, subject) で 1 人。役は店ごとの member にあり、控えには写さず毎回引く。
/// auth から店へは 60 秒・1 回きりの引換券で渡し、店は自分のクッキー (bind) のハッシュが合うときだけ控えを作る
/// </summary>
public sealed class Admins(Db control)
{
    /// <summary>引換券の寿命</summary>
    public static readonly TimeSpan TicketTtl = TimeSpan.FromSeconds(60);

    /// <summary>管理者の控えの種類 (control の session.kind)</summary>
    public const string Kind = "admin";

    /// <summary>member の役。owner と admin は管理画面とスタッフ画面、staff はスタッフ画面だけ</summary>
    public static readonly IReadOnlySet<string> Roles = new HashSet<string>(StringComparer.Ordinal) { "owner", "admin", "staff" };

    static bool FixedEquals(string a, string b) =>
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
            """, new { provider, subject, name, now });
    }

    /// <summary>店のメンバーにする (同じ人なら役を替える)。招待と登録は PR 12 で、今はコードとテストだけが呼ぶ</summary>
    public void AddMember(string shopId, long userId, string role)
    {
        if (!Roles.Contains(role)) throw new ArgumentException($"役は owner・admin・staff です: {role}", nameof(role));
        using var c = control.Open();
        c.Execute(
            "INSERT INTO member (shopId, userId, role, createdAt) VALUES (@shopId, @userId, @role, @now) ON CONFLICT (shopId, userId) DO UPDATE SET role = excluded.role",
            new { shopId, userId, role, now = Clock.Now() });
    }

    /// <summary>店のメンバーから外す。役は毎回引くので、その人の控えはすぐ通らなくなる</summary>
    public void RemoveMember(string shopId, long userId)
    {
        control.Tx((c, tx) =>
        {
            c.Execute("DELETE FROM member WHERE shopId = @shopId AND userId = @userId", new { shopId, userId }, tx);
            c.Execute("DELETE FROM session WHERE kind = 'admin' AND shopId = @shopId AND userId = @userId", new { shopId, userId }, tx);
        });
    }

    /// <summary>引換券を作る。DB にはハッシュだけ。bindHash は店のクッキーのハッシュ</summary>
    public string IssueTicket(string shopId, string bindHash, long userId)
    {
        var token = Rand.Token();
        var now = Clock.Now();
        control.Tx((c, tx) =>
        {
            c.Execute("DELETE FROM login_ticket WHERE expiresAt <= @now", new { now }, tx);
            c.Execute(
                "INSERT INTO login_ticket (tokenHash, kind, shopId, bindHash, userId, expiresAt) VALUES (@h, 'admin', @shopId, @bindHash, @userId, @expiresAt)",
                new { h = Sessions.Hash(token), shopId, bindHash, userId, expiresAt = now + (long)TicketTtl.TotalMilliseconds }, tx);
        });
        return token;
    }

    /// <summary>
    /// 引換券を使う。先に 1 本の DELETE … RETURNING で消してから確かめる (外れた券も二度と使えない)。
    /// 期限内・今の店・種類が admin・bind のクッキーのハッシュが合うときだけ人の id を返す
    /// </summary>
    public long? Redeem(string? ticket, string shopId, string? bind)
    {
        if (string.IsNullOrEmpty(ticket)) return null;
        using var c = control.Open();
        var row = c.QuerySingleOrDefault<TicketRow>(
            "DELETE FROM login_ticket WHERE tokenHash = @h RETURNING kind AS Kind, shopId AS ShopId, bindHash AS BindHash, userId AS UserId, expiresAt AS ExpiresAt",
            new { h = Sessions.Hash(ticket) });
        if (row is null || row.ExpiresAt <= Clock.Now() || row.Kind != Kind || row.ShopId != shopId) return null;
        if (string.IsNullOrEmpty(bind) || !FixedEquals(row.BindHash, Sessions.Hash(bind))) return null;
        return row.UserId;
    }

    /// <summary>今の店のメンバーなら控えを作ってトークンを返す。メンバーでなければ null</summary>
    public string? CreateSession(string shopId, long userId)
    {
        var token = Rand.Token();
        var now = Clock.Now();
        return control.Tx((c, tx) =>
        {
            if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM member WHERE shopId = @shopId AND userId = @userId", new { shopId, userId }, tx) == 0)
                return null;
            c.Execute("DELETE FROM session WHERE expiresAt <= @now", new { now }, tx);
            c.Execute(
                "INSERT INTO session (tokenHash, kind, shopId, userId, createdAt, expiresAt) VALUES (@h, 'admin', @shopId, @userId, @now, @expiresAt)",
                new { h = Sessions.Hash(token), shopId, userId, now, expiresAt = now + (long)Sessions.Ttl.TotalMilliseconds }, tx);
            return token;
        });
    }

    /// <summary>
    /// 控えを、トークンのハッシュ・今の店・種類 admin の 3 つで引く。役はいま member にあるもの (外されていれば null)。
    /// 画面の役は single と同じ 2 つにする (owner と admin は admin)
    /// </summary>
    public Session? Find(string? token, string shopId)
    {
        if (string.IsNullOrEmpty(token)) return null;
        using var c = control.Open();
        return c.QuerySingleOrDefault<Session>(
            """
            SELECT u.provider || ':' || u.subject AS Subject, u.name AS Name, CASE m.role WHEN 'staff' THEN 'staff' ELSE 'admin' END AS Role, s.expiresAt AS ExpiresAt FROM session s
            JOIN member m ON m.shopId = s.shopId AND m.userId = s.userId
            JOIN admin_user u ON u.id = s.userId
            WHERE s.tokenHash = @h AND s.kind = 'admin' AND s.shopId = @shopId AND s.expiresAt > @now AND m.role IN ('owner', 'admin', 'staff')
            """, new { h = Sessions.Hash(token), shopId, now = Clock.Now() });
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
    }
}

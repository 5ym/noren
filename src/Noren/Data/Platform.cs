using Microsoft.Data.Sqlite;

namespace Noren.Data;

/// <summary>
/// saas のプラットフォームの管理者 (docs/saas.md の「PR 12b」)。人は PLATFORM_ADMINS の &lt;provider&gt;:&lt;subject&gt; だけで、画面から足す道は無い。
/// 店を作ってその owner を招き、IdP を失った owner の代わりを招く。どちらもプラットフォームの招待 (platform_invite) で、
/// 承認すると受けた人がその店のただ 1 人のメンバー (owner) になる。控えは control の session (種類 platform・店は空)
/// </summary>
public sealed class Platform(Db control, IReadOnlySet<string> admins)
{
    /// <summary>プラットフォームの管理者の控えと券の種類 (control の session.kind と login_ticket.kind)</summary>
    public const string Kind = "platform";

    /// <summary>PLATFORM_ADMINS に誰かいるか。いなければ app. は 404</summary>
    public bool Enabled => admins.Count > 0;

    /// <summary>
    /// PLATFORM_ADMINS を読む。, 区切りの &lt;provider&gt;:&lt;subject&gt; (admin_user の鍵と同じ。Google は google:&lt;sub&gt;、Microsoft は microsoft:&lt;tid&gt;:&lt;oid&gt;)。
    /// 形が違えば起動しない。空なら誰もいない
    /// </summary>
    public static IReadOnlySet<string> ParseAdmins(string? value)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value)) return set;
        foreach (var raw in value.Split(','))
        {
            var entry = raw.Trim();
            var colon = entry.IndexOf(':', StringComparison.Ordinal);
            var provider = colon < 0 ? entry : entry[..colon];
            if (colon < 0 || provider is not ("google" or "microsoft") || entry.Length == colon + 1 || entry.Any(char.IsWhiteSpace))
                throw new InvalidOperationException($"PLATFORM_ADMINS は , 区切りの google:<sub> か microsoft:<tid>:<oid> です: {entry}");
            set.Add(entry);
        }
        return set;
    }

    /// <summary>引換券を作る (auth の IdP の戻りで)。店は持たない</summary>
    public string IssueTicket(string bindHash, long userId)
    {
        var token = Rand.Token();
        var now = Clock.Now();
        control.Tx((c, tx) =>
        {
            c.Execute("DELETE FROM login_ticket WHERE expiresAt <= @now", new { now }, tx);
            c.Execute(
                "INSERT INTO login_ticket (tokenHash, kind, shopId, bindHash, userId, expiresAt) VALUES (@h, 'platform', '', @bindHash, @userId, @expiresAt)",
                new { h = Sessions.Hash(token), bindHash, userId, expiresAt = now + (long)Admins.TicketTtl.TotalMilliseconds }, tx);
        });
        return token;
    }

    /// <summary>
    /// 引換券を使い、PLATFORM_ADMINS にいる人なら控えを作ってトークンを返す。券は先に消してから確かめる (外れた券も二度と使えない)。
    /// 期限内・種類 platform・bind のクッキーのハッシュが合い、人が PLATFORM_ADMINS にいるときだけ
    /// </summary>
    public string? SignIn(string? ticket, string? bind)
    {
        if (string.IsNullOrEmpty(ticket) || string.IsNullOrEmpty(bind)) return null;
        return control.Tx((c, tx) =>
        {
            var row = c.Query<TicketRow>(
                "DELETE FROM login_ticket WHERE tokenHash = @h RETURNING kind AS Kind, bindHash AS BindHash, userId AS UserId, expiresAt AS ExpiresAt",
                new { h = Sessions.Hash(ticket) }, tx).SingleOrDefault();
            var now = Clock.Now();
            if (row is null || row.ExpiresAt <= now || row.Kind != Kind || !Admins.FixedEquals(row.BindHash, Sessions.Hash(bind))) return null;
            if (!IsAdmin(c, tx, row.UserId)) return null;
            var token = Rand.Token();
            c.Execute("DELETE FROM session WHERE expiresAt <= @now", new { now }, tx);
            c.Execute(
                "INSERT INTO session (tokenHash, kind, shopId, userId, createdAt, expiresAt) VALUES (@h, 'platform', '', @userId, @now, @expiresAt)",
                new { h = Sessions.Hash(token), userId = row.UserId, now, expiresAt = now + (long)Admins.SessionTtl.TotalMilliseconds }, tx);
            return token;
        });
    }

    bool IsAdmin(SqliteConnection c, SqliteTransaction? tx, long userId) =>
        c.ExecuteScalar<string?>("SELECT provider || ':' || subject FROM admin_user WHERE id = @userId", new { userId }, tx) is { } key && admins.Contains(key);

    /// <summary>控えの人 (名前)。12 時間を過ぎた・PLATFORM_ADMINS から外した人は null</summary>
    public string? Find(string? token)
    {
        using var c = control.Open();
        return MeIn(c, null, token) is { } me ? c.ExecuteScalar<string>("SELECT name FROM admin_user WHERE id = @me", new { me }) : null;
    }

    /// <summary>控えを、トークンのハッシュ・種類 platform で引き、作って 12 時間のうちで、人が今も PLATFORM_ADMINS にいれば人の id</summary>
    long? MeIn(SqliteConnection c, SqliteTransaction? tx, string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var now = Clock.Now();
        var user = c.ExecuteScalar<long?>(
            "SELECT userId FROM session WHERE tokenHash = @h AND kind = 'platform' AND expiresAt > @now AND createdAt > @oldest",
            new { h = Sessions.Hash(token), now, oldest = now - (long)Admins.SessionTtl.TotalMilliseconds }, tx);
        return user is { } u && IsAdmin(c, tx, u) ? u : null;
    }

    public void Destroy(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        using var c = control.Open();
        c.Execute("DELETE FROM session WHERE tokenHash = @h AND kind = 'platform'", new { h = Sessions.Hash(token) });
    }

    /// <summary>書き込みの結果。Forbidden は控えが無い・切れた・PLATFORM_ADMINS にいない・行が無い (何も書かない)</summary>
    public enum Outcome
    {
        Done,
        Forbidden,
        /// <summary>slug の形が違う・使えない・もう使われている (新しい店)、今の正式な slug の店が無い (owner を替える)</summary>
        Invalid,
    }

    /// <summary>書き込みの結果と、作ったときは招待のリンク (一度だけ見せる)</summary>
    public sealed record Result(Outcome Outcome, string? Link = null, string? Message = null);

    Result AsAdmin(string? token, Func<SqliteConnection, SqliteTransaction, long, Result> run) =>
        control.Tx((c, tx) => MeIn(c, tx, token) is { } me ? run(c, tx, me) : new Result(Outcome.Forbidden));

    static string Invite(SqliteConnection c, SqliteTransaction tx, string shopId, long me)
    {
        var token = Rand.Token();
        var now = Clock.Now();
        c.Execute(
            "INSERT INTO platform_invite (tokenHash, shopId, createdBy, createdAt, expiresAt) VALUES (@h, @shopId, @me, @now, @expiresAt)",
            new { h = Sessions.Hash(token), shopId, me, now, expiresAt = now + (long)Admins.InviteTtl.TotalMilliseconds }, tx);
        return token;
    }

    /// <summary>新しい店を作り、その店にプラットフォームの招待を作る。リンクは店の正式な origin の /invite</summary>
    public Result NewShop(string? token, string? slug, Func<string, string> origin) => AsAdmin(token, (c, tx, me) =>
    {
        var s = slug?.Trim() ?? "";
        if (!Shops.ValidSlug(s)) return new Result(Outcome.Invalid, Message: "その slug は使えません (小文字の英数字と -、予約語は不可)");
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM shop_slug WHERE slug = @s", new { s }, tx) > 0)
            return new Result(Outcome.Invalid, Message: "その slug はもう使われています");
        var shopId = Shops.CreateIn(c, tx, s);
        var invite = Invite(c, tx, shopId, me);
        Admins.Audit(c, tx, shopId, me, "platform.shop", new { slug = s });
        return new Result(Outcome.Done, $"{origin(s)}/invite?t={invite}");
    });

    /// <summary>今の正式な slug の店にだけ、owner を替えるプラットフォームの招待を作る (古い slug・無い slug は断る。店を作らない)</summary>
    public Result OwnerInvite(string? token, string? slug, Func<string, string> origin) => AsAdmin(token, (c, tx, me) =>
    {
        var s = slug?.Trim() ?? "";
        if (c.ExecuteScalar<string?>("SELECT id FROM shop WHERE slug = @s", new { s }, tx) is not { } shopId)
            return new Result(Outcome.Invalid, Message: "その slug の店はありません (今の正式な slug を入れてください)");
        var invite = Invite(c, tx, shopId, me);
        Admins.Audit(c, tx, shopId, me, "platform.invite", new { slug = s });
        return new Result(Outcome.Done, $"{origin(s)}/invite?t={invite}");
    });

    /// <summary>
    /// 生きている承認待ちのプラットフォームの招待を承認する。受けた人をその店のただ 1 人のメンバー (owner) にする:
    /// ほかのメンバーを役によらず全部外してその控えを消し、その店のまだ済んでいない招待を両方の表から全部消す
    /// </summary>
    public Result Approve(string? token, string? hash) => AsAdmin(token, (c, tx, me) =>
    {
        var row = c.Query<PendingRow>(
            "DELETE FROM platform_invite WHERE tokenHash = @hash AND acceptedBy IS NOT NULL AND expiresAt > @now RETURNING shopId AS ShopId, acceptedBy AS AcceptedBy",
            new { hash, now = Clock.Now() }, tx).SingleOrDefault();
        if (row is null) return new Result(Outcome.Forbidden);
        var (shopId, user) = (row.ShopId, row.AcceptedBy);
        var removed = c.Query<Admins.MemberRow>(
            "SELECT userId AS UserId, role AS Role FROM member WHERE shopId = @shopId AND userId <> @user ORDER BY userId", new { shopId, user }, tx);
        c.Execute("DELETE FROM session WHERE kind = 'admin' AND shopId = @shopId AND (userId IS NULL OR userId <> @user)", new { shopId, user }, tx);
        c.Execute("DELETE FROM member WHERE shopId = @shopId AND userId <> @user", new { shopId, user }, tx);
        c.Execute(
            "INSERT INTO member (shopId, userId, role, createdAt) VALUES (@shopId, @user, 'owner', @now) ON CONFLICT (shopId, userId) DO UPDATE SET role = 'owner'",
            new { shopId, user, now = Clock.Now() }, tx);
        c.Execute("DELETE FROM invite WHERE shopId = @shopId", new { shopId }, tx);
        c.Execute("DELETE FROM platform_invite WHERE shopId = @shopId", new { shopId }, tx);
        Admins.Audit(c, tx, shopId, me, "platform.approve", new
        {
            userId = user,
            code = Admins.Code(shopId, user),
            removed = removed.Select(m => new { userId = m.UserId, role = m.Role }),
        });
        return new Result(Outcome.Done);
    });

    /// <summary>プラットフォームの招待を取り消す (期限切れも)。店の招待には届かない</summary>
    public Result Cancel(string? token, string? hash) => AsAdmin(token, (c, tx, me) =>
    {
        var shopId = c.ExecuteScalar<string?>("DELETE FROM platform_invite WHERE tokenHash = @hash RETURNING shopId", new { hash }, tx);
        if (shopId is null) return new Result(Outcome.Forbidden);
        Admins.Audit(c, tx, shopId, me, "platform.cancel", new { });
        return new Result(Outcome.Done);
    });

    public sealed class InviteRow
    {
        public string TokenHash { get; set; } = "";
        public string ShopId { get; set; } = "";
        public string Slug { get; set; } = "";
        public long? AcceptedBy { get; set; }
        public string? AcceptedName { get; set; }
        public string? AcceptedProvider { get; set; }
        public long ExpiresAt { get; set; }
    }

    /// <summary>プラットフォームの招待の一覧 (期限切れも、取り消せるよう返す)</summary>
    public List<InviteRow> Invites()
    {
        using var c = control.Open();
        return c.Query<InviteRow>(
            """
            SELECT i.tokenHash AS TokenHash, i.shopId AS ShopId, s.slug AS Slug, i.acceptedBy AS AcceptedBy, u.name AS AcceptedName, u.provider AS AcceptedProvider, i.expiresAt AS ExpiresAt
            FROM platform_invite i JOIN shop s ON s.id = i.shopId LEFT JOIN admin_user u ON u.id = i.acceptedBy ORDER BY i.createdAt
            """);
    }

    sealed class TicketRow
    {
        public string Kind { get; set; } = "";
        public string BindHash { get; set; } = "";
        public long UserId { get; set; }
        public long ExpiresAt { get; set; }
    }

    sealed class PendingRow
    {
        public string ShopId { get; set; } = "";
        public long AcceptedBy { get; set; }
    }
}

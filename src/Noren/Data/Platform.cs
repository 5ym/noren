using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Noren.Data;

/// <summary>
/// saas のプラットフォームの管理者 (docs/saas.md の「PR 12b」)。人は PLATFORM_ADMINS の &lt;provider&gt;:&lt;subject&gt; だけで、画面から足す道は無い。
/// 店を作り、その最初の owner を招く (登録は招待だけ。owner の戻し方は無い)。控えは control の session (種類 platform・店は空)
/// </summary>
public sealed class Platform(Db control, IReadOnlySet<string> admins)
{
    /// <summary>プラットフォームの管理者の控えと券の種類 (control の session.kind と login_ticket.kind)</summary>
    public const string Kind = "platform";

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
            var subject = colon < 0 ? "" : entry[(colon + 1)..];
            // Google の sub は ':' を含まず、Microsoft は <tid>:<oid> の 2 つ (打ち間違いを起動のときに知らせる)
            var parts = subject.Split(':');
            if (colon < 0 || entry.Any(char.IsWhiteSpace) || parts.Any(p => p.Length == 0)
                || (provider, parts.Length) is not (("google", 1) or ("microsoft", 2)))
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
    /// 券を使った結果。Token は控え。Key は券と bind が通った人の &lt;provider&gt;:&lt;subject&gt;
    /// (PLATFORM_ADMINS にいなければ Token は null で、本人に入れる値を見せる。最初の管理者が自分の値を知る道)
    /// </summary>
    public sealed record SignInResult(string? Token, string? Key);

    /// <summary>
    /// 引換券を使い、PLATFORM_ADMINS にいる人なら控えを作る。券は先に消してから確かめる (外れた券も二度と使えない)。
    /// 期限内・種類 platform・bind のクッキーのハッシュが合うときだけ。いない人には鍵だけを返し、控えは作らない
    /// </summary>
    public SignInResult SignIn(string? ticket, string? bind)
    {
        var none = new SignInResult(null, null);
        if (string.IsNullOrEmpty(ticket) || string.IsNullOrEmpty(bind)) return none;
        return control.Tx((c, tx) =>
        {
            var row = c.Query<TicketRow>(
                "DELETE FROM login_ticket WHERE tokenHash = @h RETURNING kind AS Kind, bindHash AS BindHash, userId AS UserId, expiresAt AS ExpiresAt",
                Sql.Args(new { h = Sessions.Hash(ticket) }), tx).SingleOrDefault();
            var now = Clock.Now();
            if (row is null || row.ExpiresAt <= now || row.Kind != Kind || !Admins.FixedEquals(row.BindHash, Sessions.Hash(bind))) return none;
            var key = KeyOf(c, tx, row.UserId);
            if (key is null || !admins.Contains(key)) return new SignInResult(null, key);
            var token = Rand.Token();
            c.Execute("DELETE FROM session WHERE expiresAt <= @now", new { now }, tx);
            c.Execute(
                "INSERT INTO session (tokenHash, kind, shopId, userId, createdAt, expiresAt) VALUES (@h, 'platform', '', @userId, @now, @expiresAt)",
                new { h = Sessions.Hash(token), userId = row.UserId, now, expiresAt = now + (long)Admins.SessionTtl.TotalMilliseconds }, tx);
            return new SignInResult(token, key);
        });
    }

    static string? KeyOf(SqliteConnection c, SqliteTransaction? tx, long userId) =>
        c.ExecuteScalar<string?>("SELECT provider || ':' || subject FROM admin_user WHERE id = @userId", Sql.Args(new { userId }), tx);

    bool IsAdmin(SqliteConnection c, SqliteTransaction? tx, long userId) => KeyOf(c, tx, userId) is { } key && admins.Contains(key);

    /// <summary>控えの人 (名前)。12 時間を過ぎた・PLATFORM_ADMINS から外した人は null</summary>
    public string? Find(string? token)
    {
        using var c = control.Open();
        return MeIn(c, null, token) is { } me ? c.ExecuteScalar<string>("SELECT name FROM admin_user WHERE id = @me", Sql.Args(new { me })) : null;
    }

    /// <summary>控えを、トークンのハッシュ・種類 platform で引き、作って 12 時間のうちで、人が今も PLATFORM_ADMINS にいれば人の id</summary>
    long? MeIn(SqliteConnection c, SqliteTransaction? tx, string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var now = Clock.Now();
        var user = c.ExecuteScalar<long?>(
            "SELECT userId FROM session WHERE tokenHash = @h AND kind = 'platform' AND expiresAt > @now AND createdAt > @oldest",
            Sql.Args(new { h = Sessions.Hash(token), now, oldest = now - (long)Admins.SessionTtl.TotalMilliseconds }), tx);
        return user is { } u && IsAdmin(c, tx, u) ? u : null;
    }

    public void Destroy(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        using var c = control.Open();
        c.Execute("DELETE FROM session WHERE tokenHash = @h AND kind = 'platform'", new { h = Sessions.Hash(token) });
    }

    /// <summary>書き込みの結果。Forbidden は控えが無い・切れた・PLATFORM_ADMINS にいない (何も書かない)</summary>
    public enum Outcome
    {
        Done,
        Forbidden,
        /// <summary>slug の形が違う・予約語・もう使われている (何も書かない)</summary>
        Invalid,
    }

    /// <summary>書き込みの結果と、作ったときは招待のリンク (一度だけ見せる)</summary>
    public sealed record Result(Outcome Outcome, string? Link = null, string? Message = null);

    Result AsAdmin(string? token, Func<SqliteConnection, SqliteTransaction, long, Result> run) =>
        control.Tx((c, tx) => MeIn(c, tx, token) is { } me ? run(c, tx, me) : new Result(Outcome.Forbidden));

    /// <summary>
    /// 新しい店を作り、その店に最初の owner の招待を作る (1 つのトランザクションで、記録も)。リンクは店の正式な origin の /invite。
    /// slug の形が違う・予約語・使った slug (古い slug も) なら何も書かずに Invalid
    /// </summary>
    public Result NewShop(string? token, string? slug, Func<string, string> origin) => AsAdmin(token, (c, tx, me) =>
    {
        var s = slug?.Trim() ?? "";
        if (!Shops.ValidSlug(s)) return new Result(Outcome.Invalid, Message: "その slug は使えません (小文字の英数字と -、予約語は不可)");
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM shop_slug WHERE slug = @s", Sql.Args(new { s }), tx) > 0)
        {
            // 今の正式な slug の店にまだ誰もいなければ、店を作らずに最初の owner の招待を出し直す
            // (リンクを失くした・ボタンを 2 度押した・期限が切れたとき。古いリンクは使えなくなる)
            if (c.ExecuteScalar<string?>("SELECT id FROM shop WHERE slug = @s", Sql.Args(new { s }), tx) is not { } empty
                || c.ExecuteScalar<long>("SELECT COUNT(*) FROM member WHERE shopId = @empty", Sql.Args(new { empty }), tx) > 0)
                return new Result(Outcome.Invalid, Message: "その slug はもう使われています");
            c.Execute("DELETE FROM invite WHERE shopId = @empty", new { empty }, tx);
            var again = Admins.FirstOwnerInviteIn(c, tx, empty, me);
            Admins.Audit(c, tx, empty, me, "platform.invite", new JsonObject { ["slug"] = s });
            return new Result(Outcome.Done, $"{origin(s)}/invite?t={again}", "owner のいない既にある店です。招待を出し直したので、前のリンクは使えなくなりました");
        }
        var shopId = Shops.CreateIn(c, tx, s);
        var invite = Admins.FirstOwnerInviteIn(c, tx, shopId, me);
        Admins.Audit(c, tx, shopId, me, "platform.shop", new JsonObject { ["slug"] = s });
        return new Result(Outcome.Done, $"{origin(s)}/invite?t={invite}");
    });

    /// <summary>
    /// 店を止める・戻す (docs/saas.md の「PR 17a」)。相手は今の正式な slug の店だけ (古い slug・知らない slug は Invalid)。記録も同じトランザクションで。
    /// Stripe には何もしない。止めた店は入口の次の門番が公開の画面と新しい注文を断る
    /// </summary>
    public Result SetPaused(string? token, string? slug, bool paused) => AsAdmin(token, (c, tx, me) =>
    {
        var s = slug?.Trim() ?? "";
        if (!Shops.ValidSlug(s) || c.ExecuteScalar<string?>("SELECT id FROM shop WHERE slug = @s", Sql.Args(new { s }), tx) is not { } shopId)
            return new Result(Outcome.Invalid, Message: "その slug の店はありません (今の正式な slug を入れてください)");
        c.Execute(paused
            ? "UPDATE shop SET pausedAt = coalesce(pausedAt, @now) WHERE id = @shopId"
            : "UPDATE shop SET pausedAt = NULL WHERE id = @shopId", new { shopId, now = Clock.Now() }, tx);
        Admins.Audit(c, tx, shopId, me, paused ? "platform.pause" : "platform.resume", new JsonObject { ["slug"] = s });
        return new Result(Outcome.Done, Message: paused ? $"{s} を止めました" : $"{s} を戻しました");
    });

    /// <summary>
    /// 店のドメインを放す (docs/saas.md の「PR 18」の「戻れないとき」。Cloudflare は呼ぶ側が先に消した)。
    /// 呼ぶ側が始めに読んだ店 (shopId) の行だけを消し、正式なドメインならサブドメインに戻す
    /// </summary>
    public Result ReleaseDomain(string? token, string hostname, string shopId) => AsAdmin(token, (c, tx, me) =>
    {
        if (!Domains.RemoveIn(c, tx, hostname, shopId))
            return new Result(Outcome.Invalid, Message: "そのドメインはその間に外されました (もう一度確かめてください)");
        Admins.Audit(c, tx, shopId, me, "platform.domain.release", new JsonObject { ["hostname"] = hostname });
        return new Result(Outcome.Done, Message: $"{hostname} を放しました");
    });

    sealed class TicketRow
    {
        public string Kind { get; set; } = "";
        public string BindHash { get; set; } = "";
        public long UserId { get; set; }
        public long ExpiresAt { get; set; }
    }
}

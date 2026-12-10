using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Noren.Data;

/// <summary>
/// 店の独自ドメインの行 (control の shop_domain と shop.domain。docs/saas.md の「PR 18」)。
/// 行は店とドメインの結び付きと持ち主の確認の TXT の値 (token) と確かめた時だけを持ち、Cloudflare の状態は写さない。
/// 確かめた行 (verifiedAt) だけが入口で店になる
/// </summary>
public sealed partial class Domains(Db control)
{
    /// <summary>店ごとの行の数の上限 (Cloudflare は数で課金)</summary>
    public const int MaxPerShop = 3;

    /// <summary>ラベルは英数字と - (端は - でない)・63 文字まで。点を 1 つ以上</summary>
    [GeneratedRegex(@"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex NameShape();

    /// <summary>小文字の ASCII の host (日本語のドメインは xn-- の形)。最後のラベルは数字だけでない (IP を断る)・253 文字まで</summary>
    public static bool ValidName(string? name) =>
        name is { Length: <= 253 } && NameShape().IsMatch(name) && !name[(name.LastIndexOf('.') + 1)..].All(char.IsAsciiDigit);

    /// <summary>name が domain と同じかその下か</summary>
    static bool Under(string name, string domain) => name == domain || name.EndsWith("." + domain, StringComparison.Ordinal);

    public sealed class Row
    {
        public string Hostname { get; set; } = "";
        public string Token { get; set; } = "";
        public long? VerifiedAt { get; set; }
        /// <summary>足した時 (書き換えない。確かめないまま期限を過ぎた行は戻らない)</summary>
        public long CreatedAt { get; set; }
        /// <summary>店の正式なドメイン</summary>
        public bool Canonical { get; set; }
    }

    /// <summary>店の行 (足した順)</summary>
    public List<Row> Of(string shopId)
    {
        using var c = control.Open();
        return c.Query<Row>(
            """
            SELECT d.hostname AS Hostname, d.token AS Token, d.verifiedAt AS VerifiedAt, d.createdAt AS CreatedAt, s.domain IS d.hostname AS Canonical
            FROM shop_domain d JOIN shop s ON s.id = d.shopId WHERE d.shopId = @shopId ORDER BY d.createdAt, d.hostname
            """, Sql.Args(new { shopId })).ToList();
    }

    /// <summary>行がある (どの店でも)</summary>
    public bool Exists(string hostname)
    {
        using var c = control.Open();
        return c.ExecuteScalar<long>("SELECT COUNT(*) FROM shop_domain WHERE hostname = @hostname", Sql.Args(new { hostname })) > 0;
    }

    /// <summary>その名前の行を持つ店 (無ければ null)</summary>
    public string? ShopOf(string hostname)
    {
        using var c = control.Open();
        return c.ExecuteScalar<string?>("SELECT shopId FROM shop_domain WHERE hostname = @hostname", Sql.Args(new { hostname }));
    }

    /// <summary>期限切れの行を使おうとしたときの言葉</summary>
    public const string ExpiredMessage = "確かめないまま期限が過ぎました。続けるなら「外す」で外してから足し直してください (近く自動で外れます)";

    /// <summary>期限切れ (確かめておらず、cutoff より前に足した) の条件</summary>
    const string ExpiredWhere = "hostname = @hostname AND verifiedAt IS NULL AND createdAt < @cutoff";

    /// <summary>行が期限切れか</summary>
    public bool Expired(string hostname, long cutoff)
    {
        using var c = control.Open();
        return c.ExecuteScalar<long>($"SELECT COUNT(*) FROM shop_domain WHERE {ExpiredWhere}", Sql.Args(new { hostname, cutoff })) > 0;
    }

    /// <summary>行がまだ期限切れなら消し、audit に残す (人は無し)。Cloudflare は呼ぶ側が消す。消したら true</summary>
    public bool Expire(string hostname, long cutoff) => control.Tx((c, tx) =>
    {
        if (c.ExecuteScalar<string?>($"SELECT shopId FROM shop_domain WHERE {ExpiredWhere}", Sql.Args(new { hostname, cutoff }), tx) is not { } shopId) return false;
        c.Execute($"DELETE FROM shop_domain WHERE {ExpiredWhere}", new { hostname, cutoff }, tx);
        Admins.Audit(c, tx, shopId, null, "domain.expire", new JsonObject { ["hostname"] = hostname });
        return true;
    });

    /// <summary>全部の行の名前 (整える仕事)</summary>
    public List<string> All()
    {
        using var c = control.Open();
        return c.Query<TextRow>("SELECT hostname AS Value FROM shop_domain ORDER BY hostname").Select(r => r.Value).ToList();
    }

    /// <summary>控えの人が今この店の owner か (Cloudflare を呼ぶ前に確かめる。書き込みは同じトランザクションでもう一度確かめる)</summary>
    public bool IsOwner(string? session, string shopId) => control.Tx((c, tx) => Admins.OwnerIn(c, tx, session, shopId) is not null);

    Admins.Outcome AsOwner(string? session, string shopId, Func<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction, long, Admins.Outcome> run) =>
        control.Tx((c, tx) => Admins.OwnerIn(c, tx, session, shopId) is { } me ? run(c, tx, me) : Admins.Outcome.Forbidden);

    /// <summary>
    /// 行を足す (自分の店の行ならそのまま)。名前の形・SAAS_BASE_DOMAIN・MAIL_FROM_DOMAIN・CNAME の向け先とその下・別の店の行・店の上限を断る。
    /// 期限切れ (cutoff より前に足して確かめていない) の自分の行は断る (外して足し直す)。Name は小文字にした名前
    /// </summary>
    public (Admins.Outcome Outcome, string? Message, string? Name) Add(string? session, string shopId, string? hostname, SaasConfig saas, string target, long cutoff)
    {
        var name = hostname?.Trim().ToLowerInvariant() ?? "";
        if (!ValidName(name)) return (Admins.Outcome.Invalid, "ドメインの形が違います (shop.example.com の形で。日本語のドメインは xn-- の形で入れます)", null);
        if (Under(name, saas.BaseDomain) || Under(name, saas.MailFromDomain) || Under(name, target))
            return (Admins.Outcome.Invalid, "そのドメインは使えません", null);
        string? message = null;
        var outcome = AsOwner(session, shopId, (c, tx, me) =>
        {
            if (c.ExecuteScalar<string?>("SELECT shopId FROM shop_domain WHERE hostname = @name", Sql.Args(new { name }), tx) is { } owner)
            {
                if (owner == shopId)
                {
                    if (c.ExecuteScalar<long>($"SELECT COUNT(*) FROM shop_domain WHERE {ExpiredWhere}", Sql.Args(new { hostname = name, cutoff }), tx) == 0) return Admins.Outcome.Done;
                    message = ExpiredMessage;
                    return Admins.Outcome.Invalid;
                }
                message = "そのドメインは他の店が使っています (心当たりが無ければ運用者に問い合わせてください)";
                return Admins.Outcome.Invalid;
            }
            if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM shop_domain WHERE shopId = @shopId", Sql.Args(new { shopId }), tx) >= MaxPerShop)
            {
                message = $"ドメインは店に {MaxPerShop} つまでです。使わないものを外してください";
                return Admins.Outcome.Invalid;
            }
            c.Execute("INSERT INTO shop_domain (hostname, shopId, token, createdAt) VALUES (@name, @shopId, @token, @now)",
                new { name, shopId, token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), now = Clock.Now() }, tx);
            Admins.Audit(c, tx, shopId, me, "domain.add", new JsonObject { ["hostname"] = name });
            return Admins.Outcome.Done;
        });
        return (outcome, message, outcome == Admins.Outcome.Done ? name : null);
    }

    /// <summary>
    /// 正式にする (Cloudflare と TXT は呼ぶ側が確かめた)。行がまだこの店のもので token も同じで、期限切れでない (確かめたか cutoff 以後に足した) ときだけ書く
    /// </summary>
    public Admins.Outcome MakeCanonical(string? session, string shopId, string hostname, string token, long cutoff) => AsOwner(session, shopId, (c, tx, me) =>
    {
        if (c.Execute(
                """
                UPDATE shop_domain SET verifiedAt = coalesce(verifiedAt, @now)
                WHERE hostname = @hostname AND shopId = @shopId AND token = @token AND (verifiedAt IS NOT NULL OR createdAt >= @cutoff)
                """,
                new { hostname, shopId, token, cutoff, now = Clock.Now() }, tx) != 1)
            return Admins.Outcome.Invalid;
        c.Execute("UPDATE shop SET domain = @hostname WHERE id = @shopId", new { hostname, shopId }, tx);
        Admins.Audit(c, tx, shopId, me, "domain.canonical", new JsonObject { ["hostname"] = hostname });
        return Admins.Outcome.Done;
    });

    /// <summary>行を消す (Cloudflare は呼ぶ側が先に消した)。正式なドメインならサブドメインに戻す</summary>
    public Admins.Outcome Remove(string? session, string shopId, string hostname) => AsOwner(session, shopId, (c, tx, me) =>
    {
        if (!RemoveIn(c, tx, hostname, shopId)) return Admins.Outcome.Invalid;
        Admins.Audit(c, tx, shopId, me, "domain.remove", new JsonObject { ["hostname"] = hostname });
        return Admins.Outcome.Done;
    });

    /// <summary>行を消し、正式なドメインならサブドメインに戻す (店の owner とプラットフォームの管理者の両方)</summary>
    internal static bool RemoveIn(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, string hostname, string shopId)
    {
        if (c.Execute("DELETE FROM shop_domain WHERE hostname = @hostname AND shopId = @shopId", new { hostname, shopId }, tx) != 1) return false;
        c.Execute("UPDATE shop SET domain = NULL WHERE id = @shopId AND domain = @hostname", new { hostname, shopId }, tx);
        return true;
    }
}

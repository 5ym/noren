namespace Noren.Data;

/// <summary>
/// 店の報告・問い合わせ (docs/saas.md の「PR 17a」)。auth. の口で誰でも送れ、app. の画面に並ぶ。表は control の report で、行は消さない。
/// 売り手の情報の開示の請求と苦情の窓口も、この 1 つの口 (取引デジタルプラットフォーム消費者保護法に当たるものとして作る)
/// </summary>
public sealed class Reports(Db control)
{
    /// <summary>種類と、画面に出す名前</summary>
    public static readonly IReadOnlyList<(string Kind, string Label)> Kinds =
    [
        ("report", "規約や法に反する店・商品の報告"),
        ("disclosure", "売り手の情報の開示の請求"),
        ("complaint", "苦情・問い合わせ"),
    ];

    public static string Label(string kind) => Kinds.FirstOrDefault(k => k.Kind == kind).Label ?? kind;

    public const int BodyMax = 2000;
    /// <summary>同じアドレスから 24 時間に受ける数</summary>
    public const int PerEmail = 5;
    /// <summary>同じ IP から 1 時間に受ける数 (CLIENT_IP_HEADER があるときだけ)</summary>
    public const int PerIp = 10;
    /// <summary>運用者の chat に知らせる、全体の 1 時間の数。超えた分は一覧にだけ出る (書くのは止めない)</summary>
    public const int NotifyPerHour = 100;

    const long Hour = 60 * 60 * 1000;
    const long Day = 24 * Hour;

    public enum Outcome
    {
        Ok,
        TooMany,
    }

    /// <summary>報告を書く。アドレスか IP が上限なら書かずに TooMany。Notify は運用者の chat に知らせてよいか</summary>
    public (Outcome Outcome, bool Notify) Add(string shopId, string kind, string email, string body, string? ip) => control.Tx((c, tx) =>
    {
        var now = Clock.Now();
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM report WHERE email = @email AND createdAt > @since", Sql.Args(new { email, since = now - Day }), tx) >= PerEmail
            || (ip is not null && c.ExecuteScalar<long>("SELECT COUNT(*) FROM report WHERE ip = @ip AND createdAt > @since", Sql.Args(new { ip, since = now - Hour }), tx) >= PerIp))
            return (Outcome.TooMany, false);
        c.Execute("INSERT INTO report (shopId, email, kind, body, ip, createdAt) VALUES (@shopId, @email, @kind, @body, @ip, @now)",
            new { shopId, email, kind, body, ip, now }, tx);
        var hour = c.ExecuteScalar<long>("SELECT COUNT(*) FROM report WHERE createdAt > @since", Sql.Args(new { since = now - Hour }), tx);
        return (Outcome.Ok, hour <= NotifyPerHour);
    });

    public sealed class Row
    {
        public long Id { get; set; }
        public string ShopId { get; set; } = "";
        public string Slug { get; set; } = "";
        public bool Paused { get; set; }
        public string Kind { get; set; } = "";
        public string Email { get; set; } = "";
        public string Body { get; set; } = "";
        public long CreatedAt { get; set; }
    }

    /// <summary>新しい順に limit 件。before があればその id より前</summary>
    public List<Row> List(long? before, int limit = 50)
    {
        using var c = control.Open();
        return c.Query<Row>(
            """
            SELECT r.id AS Id, r.shopId AS ShopId, s.slug AS Slug, s.pausedAt IS NOT NULL AS Paused, r.kind AS Kind, r.email AS Email, r.body AS Body, r.createdAt AS CreatedAt
            FROM report r JOIN shop s ON s.id = r.shopId
            WHERE r.id < @before ORDER BY r.id DESC LIMIT @limit
            """,
            Sql.Args(new { before = before ?? long.MaxValue, limit }));
    }
}

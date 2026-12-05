using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace Noren.Data;

/// <summary>ログインした買う人</summary>
public sealed record Buyer
{
    public long Id { get; init; }
    public string Email { get; init; } = "";
}

/// <summary>
/// 買う人のメールのログイン (docs/saas.md の「PR 6」)。表は control の DB (店をまたぐもの) にある。
/// 確認 (login_challenge) は 1 通のメールのリンクとコード。どちらも頼んだブラウザのクッキー (bind) に結ぶ。
/// トークンは 256 ビットの乱数で、DB にはハッシュだけを書く (PR 5 と同じ)。
/// </summary>
public sealed class Buyers(Db control)
{
    /// <summary>確認を頼んだブラウザに付ける値のクッキー</summary>
    public const string BindCookie = "noren_login";
    /// <summary>買う人のログインの控えのクッキー (管理者の noren_session とは別)</summary>
    public const string Cookie = "noren_buyer";
    public static readonly TimeSpan ChallengeTtl = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Ttl = TimeSpan.FromDays(30);

    const int CodeTries = 5;
    const int DailyFailures = 10;
    const int PerAddressHourly = 5;
    const int PerAddressDaily = 10;
    const int PerIpHourly = 20;
    const int ShopHourly = 100;
    const long Hour = 60 * 60 * 1000;
    const long Day = 24 * Hour;

    static string Hash(string value) => Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>コードは 6 桁しかないので、確認の id を混ぜてからハッシュにする</summary>
    static string CodeHash(string challengeId, string code) => Hash(challengeId + ":" + code);

    /// <summary>
    /// アドレスを整える。ASCII だけを受け、ASCII の小文字にする (Unicode の大文字と小文字の変換で別のアドレスと重ならないため)。
    /// 形がおかしければ null
    /// </summary>
    public static string? Normalize(string? email)
    {
        var e = email?.Trim();
        if (string.IsNullOrEmpty(e) || e.Length > 254) return null;
        foreach (var ch in e)
            if (ch is <= ' ' or > '~') return null;
        var at = e.IndexOf('@');
        if (at <= 0 || at != e.LastIndexOf('@') || at == e.Length - 1 || !e[(at + 1)..].Contains('.')) return null;
        return e.ToLowerInvariant();
    }

    /// <summary>
    /// 確認を始める。Send が偽なら上限を超えたので、確認を作らず送らない (答えは同じにする)。
    /// 同じアドレスの前の確認は使えなくし、行は上限を数えるために 24 時間残す
    /// </summary>
    public sealed record Started(string? Bind, string Code, string Link, bool Send);

    public Started Start(string email, string? ip)
    {
        var now = Clock.Now();
        var id = Rand.Token();
        var bind = Rand.Token();
        var link = Rand.Token();
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        var send = control.Tx((c, tx) =>
        {
            c.Execute("DELETE FROM login_challenge WHERE createdAt <= @old", new { old = now - Day }, tx);
            var since = now - Hour;
            var perAddress = c.ExecuteScalar<long>("SELECT COUNT(*) FROM login_challenge WHERE email = @email AND createdAt > @since", new { email, since }, tx);
            var perAddressDay = c.ExecuteScalar<long>("SELECT COUNT(*) FROM login_challenge WHERE email = @email AND createdAt > @day", new { email, day = now - Day }, tx);
            var total = c.ExecuteScalar<long>("SELECT COUNT(*) FROM login_challenge WHERE createdAt > @since", new { since }, tx);
            var perIp = ip is null ? 0 : c.ExecuteScalar<long>("SELECT COUNT(*) FROM login_challenge WHERE ip = @ip AND createdAt > @since", new { ip, since }, tx);
            if (perAddress >= PerAddressHourly || perAddressDay >= PerAddressDaily || total >= ShopHourly || perIp >= PerIpHourly) return false;
            c.Execute("UPDATE login_challenge SET codeHash = NULL, linkHash = NULL WHERE email = @email", new { email }, tx);
            c.Execute(
                """
                INSERT INTO login_challenge (id, email, bindHash, codeHash, linkHash, ip, failures, createdAt, expiresAt)
                VALUES (@id, @email, @bindHash, @codeHash, @linkHash, @ip, 0, @now, @expiresAt)
                """,
                new { id, email, bindHash = Hash(bind), codeHash = CodeHash(id, code), linkHash = Hash(link), ip, now, expiresAt = now + (long)ChallengeTtl.TotalMilliseconds }, tx);
            return true;
        });
        // 送らないときは確認を作っていないので、bind のクッキーは付け替えない (前の確認のコードを使えるまま残す)
        return new Started(send ? bind : null, code, link, send);
    }

    /// <summary>リンクの結果。OtherBrowser はリンクは生きているが、頼んだブラウザではない</summary>
    public enum LinkResult { Ok, Invalid, OtherBrowser }

    /// <summary>リンクで確かめる。頼んだブラウザ (bind のクッキー) でだけ通し、通ったら確認を使えなくする</summary>
    public (LinkResult Result, string? Email) VerifyLink(string? link, string? bind)
    {
        if (string.IsNullOrEmpty(link)) return (LinkResult.Invalid, null);
        var now = Clock.Now();
        return control.Tx((c, tx) =>
        {
            var row = c.Query<ChallengeRow>(
                "SELECT id AS Id, email AS Email, bindHash AS BindHash FROM login_challenge WHERE linkHash = @h AND expiresAt > @now",
                new { h = Hash(link), now }, tx).SingleOrDefault();
            if (row is null) return (LinkResult.Invalid, (string?)null);
            if (string.IsNullOrEmpty(bind) || !FixedEquals(row.BindHash, Hash(bind))) return (LinkResult.OtherBrowser, null);
            Spend(c, tx, row.Id);
            return (LinkResult.Ok, row.Email);
        });
    }

    /// <summary>コードの結果。Locked はこの確認かアドレスのまちがいが上限に来た (リンクだけ使える)</summary>
    public enum CodeResult { Ok, Wrong, Locked, Invalid }

    /// <summary>
    /// コードで確かめる。bind のクッキーの確認に対してだけ試せる。比べる前に 1 本の UPDATE でまちがいを 1 増やし
    /// (この確認で 5 回未満、アドレスの 24 時間の合計が 10 未満のときだけ)、合っていたら同じトランザクションで 1 戻す
    /// </summary>
    public (CodeResult Result, string? Email) VerifyCode(string? bind, string? code)
    {
        if (string.IsNullOrEmpty(bind)) return (CodeResult.Invalid, null);
        var now = Clock.Now();
        var typed = new string((code ?? "").Where(char.IsAsciiDigit).ToArray());
        return control.Tx((c, tx) =>
        {
            var row = c.Query<ChallengeRow>(
                "SELECT id AS Id, email AS Email, codeHash AS CodeHash FROM login_challenge WHERE bindHash = @h AND expiresAt > @now AND codeHash IS NOT NULL",
                new { h = Hash(bind), now }, tx).SingleOrDefault();
            if (row is null) return (CodeResult.Invalid, (string?)null);
            var counted = c.Execute(
                """
                UPDATE login_challenge SET failures = failures + 1
                WHERE id = @id AND failures < @tries
                  AND (SELECT COALESCE(SUM(failures), 0) FROM login_challenge WHERE email = @email AND createdAt > @since) < @daily
                """,
                new { id = row.Id, tries = CodeTries, email = row.Email, since = now - Day, daily = DailyFailures }, tx);
            if (counted == 0) return (CodeResult.Locked, null);
            if (typed.Length != 6 || !FixedEquals(row.CodeHash!, CodeHash(row.Id, typed))) return (CodeResult.Wrong, null);
            c.Execute("UPDATE login_challenge SET failures = failures - 1 WHERE id = @id", new { id = row.Id }, tx);
            Spend(c, tx, row.Id);
            return (CodeResult.Ok, row.Email);
        });
    }

    static void Spend(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, string id) =>
        c.Execute("UPDATE login_challenge SET codeHash = NULL, linkHash = NULL, expiresAt = 0 WHERE id = @id", new { id }, tx);

    static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));

    /// <summary>確かめたアドレスの買う人を作るか引き、その店の控えを作る。クッキーに入れるトークンを返す</summary>
    public string SignIn(string email, string shopId)
    {
        var now = Clock.Now();
        var token = Rand.Token();
        control.Tx((c, tx) =>
        {
            c.Execute("INSERT INTO buyer (email, createdAt) VALUES (@email, @now) ON CONFLICT(email) DO NOTHING", new { email, now }, tx);
            var buyerId = c.ExecuteScalar<long>("SELECT id FROM buyer WHERE email = @email", new { email }, tx);
            c.Execute(
                "INSERT INTO session (tokenHash, kind, shopId, buyerId, createdAt, expiresAt) VALUES (@h, 'buyer', @shopId, @buyerId, @now, @expiresAt)",
                new { h = Hash(token), shopId, buyerId, now, expiresAt = now + (long)Ttl.TotalMilliseconds }, tx);
            c.Execute("DELETE FROM session WHERE expiresAt <= @now", new { now }, tx);
        });
        return token;
    }

    /// <summary>その店の、生きている買う人の控えだけ引く</summary>
    public Buyer? Find(string? token, string shopId)
    {
        if (string.IsNullOrEmpty(token)) return null;
        using var c = control.Open();
        return c.QuerySingleOrDefault<Buyer>(
            """
            SELECT b.id AS Id, b.email AS Email FROM session s JOIN buyer b ON b.id = s.buyerId
            WHERE s.tokenHash = @h AND s.kind = 'buyer' AND s.shopId = @shopId AND s.expiresAt > @now
            """,
            new { h = Hash(token), shopId, now = Clock.Now() });
    }

    public void SignOut(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        using var c = control.Open();
        c.Execute("DELETE FROM session WHERE tokenHash = @h AND kind = 'buyer'", new { h = Hash(token) });
    }

    sealed class ChallengeRow
    {
        public string Id { get; set; } = "";
        public string Email { get; set; } = "";
        public string BindHash { get; set; } = "";
        public string? CodeHash { get; set; }
    }
}

/// <summary>
/// 買う人のログインの設定。BUYER_LOGIN=email のときだけ開き、control の DB (CONTROL_DB_PATH、無ければ DB_PATH の横の control.db) を作る。
/// CLIENT_IP_HEADER は前段が必ず付け直すヘッダのときだけ入れる (無ければ IP の上限はかけない)
/// </summary>
public sealed record BuyerLoginConfig(bool Enabled, string ControlPath, string? IpHeader)
{
    public static BuyerLoginConfig FromEnvironment() => new(
        Env.Get("BUYER_LOGIN") == "email",
        Env.Get("CONTROL_DB_PATH") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Env.Get("DB_PATH") ?? "data/noren.db"))!, "control.db"),
        Env.Get("CLIENT_IP_HEADER"));

    /// <summary>上限に使う IP。ヘッダを決めていなければ null (前段の 1 つの住所を全員で分け合わないため)</summary>
    public string? ClientIp(HttpRequest request) =>
        IpHeader is { } h && request.Headers[h].FirstOrDefault() is { Length: > 0 } v ? v.Split(',')[0].Trim() : null;
}

public static class BuyerServices
{
    /// <summary>設定を DI に入れ、開くときだけ control の DB を作って <see cref="Buyers"/> を入れる</summary>
    public static IServiceCollection AddBuyerLogin(this IServiceCollection services, BuyerLoginConfig config)
    {
        services.AddSingleton(config);
        if (config.Enabled) services.AddSingleton(new Buyers(new Db(config.ControlPath, Migrations.Control)));
        return services;
    }
}

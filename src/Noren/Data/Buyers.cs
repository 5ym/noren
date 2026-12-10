using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.IdentityModel.Tokens;
using Noren.Services;

namespace Noren.Data;

/// <summary>ログインした買う人</summary>
public sealed record Buyer
{
    public long Id { get; init; }
    /// <summary>注文に書く key (店の DB には整数の id でなくこれを書く。docs/saas.md の「PR 7」)</summary>
    public string Key { get; init; } = "";
    /// <summary>確かめたアドレス。OIDC だけの人は無い</summary>
    public string? Email { get; init; }
    /// <summary>控えを作った時刻。saas の auth. から入った控えは、出どころの auth の控えの時刻 (OIDC で入った時刻。docs/saas.md の「PR 11b」)</summary>
    public long SessionCreatedAt { get; init; }
    /// <summary>saas の IdP の名前 (buyer_identity.issuer の google・microsoft)。アドレスの無い人を画面に出すのに使う</summary>
    public string? Provider { get; init; }
    /// <summary>注文を引く key (自分と、自分にまとめた買う人)</summary>
    public IReadOnlyList<string> Keys { get; init; } = [];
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
    /// <summary>saas のログインのメールのプラットフォーム全体の上限 (SES の送信の上限を注文のメールと分け合うため。docs/saas.md の「PR 16」)</summary>
    const int PlatformHourly = 1000;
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
    /// 前の確認は消さない (他人が同じアドレスで頼んでも本人の確認は生きる)。行は上限を数えるために 24 時間残す。
    /// linkBuyerId は、通ったらアドレスをつなぐ買う人 (docs/saas.md の「PR 7」。<see cref="CanLink"/> のときだけ渡す)
    /// </summary>
    public sealed record Started(string? Bind, string Code, string Link, bool Send);

    public Started Start(string email, string? ip, long? linkBuyerId = null, string? shopId = null, string? handoffHash = null)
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
            var perAddress = c.ExecuteScalar<long>("SELECT COUNT(*) FROM login_challenge WHERE email = @email AND createdAt > @since", Sql.Args(new { email, since }), tx);
            var perAddressDay = c.ExecuteScalar<long>("SELECT COUNT(*) FROM login_challenge WHERE email = @email AND createdAt > @day", Sql.Args(new { email, day = now - Day }), tx);
            // 店全体の上限は店ごとに数える (saas で 1 つの店への濫用が、ほかの店のログインを止めないため。single は shopId の無い行どうし)
            var total = c.ExecuteScalar<long>("SELECT COUNT(*) FROM login_challenge WHERE createdAt > @since AND shopId IS @shopId", Sql.Args(new { since, shopId }), tx);
            var perIp = ip is null ? 0 : c.ExecuteScalar<long>("SELECT COUNT(*) FROM login_challenge WHERE ip = @ip AND createdAt > @since", Sql.Args(new { ip, since }), tx);
            // saas (店のある確認) は店を問わずにも数える。行は 24 時間で消えるので索引は要らない
            var platform = shopId is null ? 0 : c.ExecuteScalar<long>("SELECT COUNT(*) FROM login_challenge WHERE createdAt > @since AND shopId IS NOT NULL", Sql.Args(new { since }), tx);
            if (perAddress >= PerAddressHourly || perAddressDay >= PerAddressDaily || total >= ShopHourly || perIp >= PerIpHourly || platform >= PlatformHourly) return false;
            c.Execute(
                """
                INSERT INTO login_challenge (id, email, bindHash, codeHash, linkHash, ip, failures, createdAt, expiresAt, linkBuyerId, shopId, handoffHash)
                VALUES (@id, @email, @bindHash, @codeHash, @linkHash, @ip, 0, @now, @expiresAt, @linkBuyerId, @shopId, @handoffHash)
                """,
                new { id, email, bindHash = Hash(bind), codeHash = CodeHash(id, code), linkHash = Hash(link), ip, now, expiresAt = now + (long)ChallengeTtl.TotalMilliseconds, linkBuyerId, shopId, handoffHash }, tx);
            return true;
        });
        // 送らないときは確認を作っていないので、bind のクッキーは付け替えない (前の確認のコードを使えるまま残す)
        return new Started(send ? bind : null, code, link, send);
    }

    /// <summary>確かめたアドレスと、通ったらつなぐ買う人・戻る店と bind (確認を始めたときに決めたもの。店と bind は saas の auth. だけ)</summary>
    public sealed record Verified(string Email, long? LinkBuyerId, string? ShopId = null, string? HandoffHash = null);

    /// <summary>saas の auth.: bind のクッキーの生きている確認の、戻る店と bind (コードの欄を出すかを決める)。無ければ null</summary>
    public (string ShopId, string HandoffHash)? Pending(string? bind)
    {
        if (string.IsNullOrEmpty(bind)) return null;
        using var c = control.Open();
        var row = c.Query<ChallengeRow>(
            "SELECT id AS Id, shopId AS ShopId, handoffHash AS HandoffHash FROM login_challenge WHERE bindHash = @h AND expiresAt > @now AND codeHash IS NOT NULL",
            Sql.Args(new { h = Hash(bind), now = Clock.Now() })).SingleOrDefault();
        return row is { ShopId: { } shop, HandoffHash: { } handoff } ? (shop, handoff) : null;
    }

    /// <summary>リンクの結果。OtherBrowser はリンクは生きているが、頼んだブラウザではない</summary>
    public enum LinkResult { Ok, Invalid, OtherBrowser }

    /// <summary>リンクで確かめる。頼んだブラウザ (bind のクッキー) でだけ通し、通ったら確認を使えなくする</summary>
    public (LinkResult Result, Verified? Verified) VerifyLink(string? link, string? bind)
    {
        if (string.IsNullOrEmpty(link)) return (LinkResult.Invalid, null);
        var now = Clock.Now();
        return control.Tx((c, tx) =>
        {
            var row = c.Query<ChallengeRow>(
                "SELECT id AS Id, email AS Email, bindHash AS BindHash, linkBuyerId AS LinkBuyerId, shopId AS ShopId, handoffHash AS HandoffHash FROM login_challenge WHERE linkHash = @h AND expiresAt > @now",
                Sql.Args(new { h = Hash(link), now }), tx).SingleOrDefault();
            if (row is null) return (LinkResult.Invalid, (Verified?)null);
            if (string.IsNullOrEmpty(bind) || !FixedEquals(row.BindHash, Hash(bind))) return (LinkResult.OtherBrowser, null);
            Spend(c, tx, row.Id);
            return (LinkResult.Ok, new Verified(row.Email, row.LinkBuyerId, row.ShopId, row.HandoffHash));
        });
    }

    /// <summary>コードの結果。Locked はこの確認かアドレスのまちがいが上限に来た (リンクだけ使える)</summary>
    public enum CodeResult { Ok, Wrong, Locked, Invalid }

    /// <summary>
    /// コードで確かめる。bind のクッキーの確認に対してだけ試せる。比べる前に 1 本の UPDATE でまちがいを 1 増やし
    /// (この確認で 5 回未満、アドレスの 24 時間の合計が 10 未満のときだけ)、合っていたら同じトランザクションで 1 戻す
    /// expect (saas の auth.) があれば、確認の戻る店と bind がそれと同じときだけ試す (別の店で頼んだ確認のコードで、別の店へ戻さない)
    /// </summary>
    public (CodeResult Result, Verified? Verified) VerifyCode(string? bind, string? code, (string ShopId, string HandoffHash)? expect = null)
    {
        if (string.IsNullOrEmpty(bind)) return (CodeResult.Invalid, null);
        var now = Clock.Now();
        var typed = new string((code ?? "").Where(char.IsAsciiDigit).ToArray());
        return control.Tx((c, tx) =>
        {
            var row = c.Query<ChallengeRow>(
                "SELECT id AS Id, email AS Email, codeHash AS CodeHash, linkBuyerId AS LinkBuyerId, shopId AS ShopId, handoffHash AS HandoffHash FROM login_challenge WHERE bindHash = @h AND expiresAt > @now AND codeHash IS NOT NULL",
                Sql.Args(new { h = Hash(bind), now }), tx).SingleOrDefault();
            if (row is null) return (CodeResult.Invalid, (Verified?)null);
            if (expect is { } e && (row.ShopId != e.ShopId || row.HandoffHash != e.HandoffHash)) return (CodeResult.Invalid, null);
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
            return (CodeResult.Ok, new Verified(row.Email, row.LinkBuyerId, row.ShopId, row.HandoffHash));
        });
    }

    static void Spend(SqliteConnection c, SqliteTransaction tx, string id) =>
        c.Execute("UPDATE login_challenge SET codeHash = NULL, linkHash = NULL, expiresAt = 0 WHERE id = @id", new { id }, tx);

    static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));

    static long NewBuyer(SqliteConnection c, SqliteTransaction tx, string? email, long now) =>
        c.ExecuteScalar<long>("INSERT INTO buyer (email, createdAt) VALUES (@email, @now) RETURNING id", Sql.Args(new { email, now }), tx);

    /// <summary>その買う人の控えを作り、クッキーに入れるトークンを返す</summary>
    static string NewSession(SqliteConnection c, SqliteTransaction tx, long buyerId, string shopId, long now)
    {
        var token = Rand.Token();
        c.Execute(
            "INSERT INTO session (tokenHash, kind, shopId, buyerId, createdAt, expiresAt) VALUES (@h, 'buyer', @shopId, @buyerId, @now, @expiresAt)",
            new { h = Hash(token), shopId, buyerId, now, expiresAt = now + (long)Ttl.TotalMilliseconds }, tx);
        c.Execute("DELETE FROM session WHERE expiresAt <= @now", new { now }, tx);
        return token;
    }

    /// <summary>確かめたアドレスの買う人を作るか引き、その店の控えを作る。クッキーに入れるトークンを返す</summary>
    public string SignIn(string email, string shopId)
    {
        var now = Clock.Now();
        return control.Tx((c, tx) =>
        {
            var buyerId = c.Query<IdRow>("SELECT id AS Id FROM buyer WHERE email = @email", Sql.Args(new { email }), tx).SingleOrDefault()?.Id
                ?? NewBuyer(c, tx, email, now);
            return NewSession(c, tx, buyerId, shopId, now);
        });
    }

    /// <summary>
    /// 買う人の OIDC で通った人 (docs/saas.md の「PR 7」)。issuer と sub だけで引き、IdP のアドレスは見ない。
    /// 初めてならアドレスの無い買う人を作る。まとめた人ならまとめ先でログインする
    /// </summary>
    public string SignInOidc(string issuer, string subject, string shopId)
    {
        var now = Clock.Now();
        return control.Tx((c, tx) =>
        {
            var found = c.Query<IdRow>(
                "SELECT COALESCE(b.mergedInto, b.id) AS Id FROM buyer_identity i JOIN buyer b ON b.id = i.buyerId WHERE i.issuer = @issuer AND i.subject = @subject",
                Sql.Args(new { issuer, subject }), tx).SingleOrDefault()?.Id;
            if (found is not { } buyerId)
            {
                buyerId = NewBuyer(c, tx, null, now);
                c.Execute("INSERT INTO buyer_identity (issuer, subject, buyerId, createdAt) VALUES (@issuer, @subject, @buyerId, @now)", new { issuer, subject, buyerId, now }, tx);
            }
            return NewSession(c, tx, buyerId, shopId, now);
        });
    }

    /// <summary>OIDC から戻ってこの時間のうちだけ、アドレスをつなげる (共用の端末に残った前の人の控えに、後の人のアドレスをつながない)</summary>
    public static readonly TimeSpan LinkWindow = TimeSpan.FromMinutes(10);

    /// <summary>アドレスをつなげる控えか: アドレスの無い買う人で、控えを作ってから 10 分以内</summary>
    public static bool CanLink(Buyer buyer) => buyer.Email is null && Clock.Now() - buyer.SessionCreatedAt < (long)LinkWindow.TotalMilliseconds;

    /// <summary>
    /// 確かめたアドレスを、確認を始めた買う人につなぐ。そのアドレスの買う人がいなければアドレスを書き、
    /// いれば今の買う人をそちらへまとめる (消さない。店の DB の注文は buyer.key のまま)。まとめ先の控えを作ってトークンを返す。
    /// つなげない (アドレスがもうある・もうまとめた) ときは null
    /// </summary>
    public string? Link(long buyerId, string email, string shopId)
    {
        var now = Clock.Now();
        return control.Tx((c, tx) =>
        {
            var claimed = c.Execute("UPDATE buyer SET email = @email WHERE id = @buyerId AND email IS NULL AND mergedInto IS NULL AND NOT EXISTS (SELECT 1 FROM buyer WHERE email = @email)", new { email, buyerId }, tx);
            if (claimed == 1) return NewSession(c, tx, buyerId, shopId, now);
            var target = c.Query<IdRow>("SELECT id AS Id FROM buyer WHERE email = @email AND id != @buyerId", Sql.Args(new { email, buyerId }), tx).SingleOrDefault()?.Id;
            if (target is null) return null;
            var merged = c.Execute("UPDATE buyer SET mergedInto = @target WHERE id = @buyerId AND email IS NULL AND mergedInto IS NULL", new { target, buyerId }, tx);
            return merged == 1 ? NewSession(c, tx, target.Value, shopId, now) : null;
        });
    }

    /// <summary>その店の、生きている買う人の控えだけ引く (まとめた人の古い控えはまとめ先になる)。Keys は注文を引く key (自分と、自分にまとめた買う人)</summary>
    public Buyer? Find(string? token, string shopId)
    {
        if (string.IsNullOrEmpty(token)) return null;
        using var c = control.Open();
        var buyer = c.QuerySingleOrDefault<Buyer>(
            $"""
            SELECT b.id AS Id, b.key AS Key, b.email AS Email,
              COALESCE((SELECT a.createdAt FROM session a WHERE a.tokenHash = s.authHash AND a.kind = 'auth'), s.createdAt) AS SessionCreatedAt,
              {ProviderOf} AS Provider
            FROM session s
            JOIN buyer o ON o.id = s.buyerId JOIN buyer b ON b.id = COALESCE(o.mergedInto, o.id)
            WHERE s.tokenHash = @h AND s.kind = 'buyer' AND s.shopId = @shopId AND s.expiresAt > @now
            """,
            Sql.Args(new { h = Hash(token), shopId, now = Clock.Now() }));
        if (buyer is null) return null;
        var keys = c.Query<KeyRow>("SELECT key AS Key FROM buyer WHERE id = @id OR mergedInto = @id", Sql.Args(new { id = buyer.Id })).Select(k => k.Key).ToList();
        return buyer with { Keys = keys };
    }

    /// <summary>店の控えを消す。saas の auth. から入った控えなら、出どころの auth の控えとそこから入った店の控えも消す (<see cref="EndAuth"/>)</summary>
    public void SignOut(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        control.Tx((c, tx) =>
        {
            var authHash = c.ExecuteScalar<string?>("DELETE FROM session WHERE tokenHash = @h AND kind = 'buyer' RETURNING authHash", Sql.Args(new { h = Hash(token) }), tx);
            if (authHash is not null) EndAuth(c, tx, authHash);
        });
    }

    /// <summary>店の控えを 1 つだけ消す (ログインし直したときの前の控え。出どころの auth の控えは残す)</summary>
    public void Forget(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        using var c = control.Open();
        c.Execute("DELETE FROM session WHERE tokenHash = @h AND kind = 'buyer'", new { h = Hash(token) });
    }

    // ---- saas の auth. (docs/saas.md の「PR 11a」) ----

    /// <summary>auth の控えの種類 (control の session.kind)。shopId は空</summary>
    public const string AuthKind = "auth";

    /// <summary>券の種類 (control の login_ticket.kind)。userId は buyer の id</summary>
    public const string TicketKind = "buyer";

    /// <summary>provision_log を残す長さ</summary>
    static readonly long ProvisionKeep = 3 * 365 * Day;

    /// <summary>
    /// auth の控え。Hash はトークンのハッシュ (券と店の控えの authHash)。Email はアドレスの無い買う人 (OIDC だけ) なら null で、
    /// そのときは Provider (buyer_identity.issuer の google・microsoft) を画面に出す。CreatedAt は控えを作った時刻 (アドレスをつなぐ 10 分)
    /// </summary>
    public sealed record AuthSession(long BuyerId, string? Email, string Hash, long ExpiresAt, long CreatedAt = 0, string? Provider = null);

    /// <summary>アドレスの無い買う人の IdP の名前 (saas の buyer_identity.issuer)。アドレスの無い買う人はまとめ先にならないので、自分の行だけを見る</summary>
    const string ProviderOf = "(SELECT i.issuer FROM buyer_identity i WHERE i.buyerId = b.id ORDER BY i.createdAt LIMIT 1)";

    /// <summary>画面に出す IdP の名前</summary>
    public static string ProviderName(string? provider) => provider switch
    {
        "google" => "Google",
        "microsoft" => "Microsoft",
        _ => "外部",
    };

    /// <summary>auth の控えにアドレスをつなげるか: アドレスの無い買う人で、auth の控えを作ってから 10 分以内 (docs/saas.md の「PR 11b」)</summary>
    public static bool CanLink(AuthSession auth) => auth.Email is null && Clock.Now() - auth.CreatedAt < (long)LinkWindow.TotalMilliseconds;

    /// <summary>auth の控えと、そこから入った店の控えを消す (共用の端末で人が替わったあと、前の人の店の控えが残らないため)</summary>
    static void EndAuth(SqliteConnection c, SqliteTransaction tx, string authHash) =>
        c.Execute("DELETE FROM session WHERE (tokenHash = @h AND kind = 'auth') OR authHash = @h", new { h = authHash }, tx);

    /// <summary>auth の控えを消す (「別のアドレスで」)</summary>
    public void EndAuth(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        control.Tx((c, tx) => EndAuth(c, tx, Hash(token)));
    }

    /// <summary>新しい auth の控え (30 日) を作り、クッキーに入れるトークンを返す</summary>
    static string NewAuth(SqliteConnection c, SqliteTransaction tx, long buyerId, long now)
    {
        var token = Rand.Token();
        c.Execute(
            "INSERT INTO session (tokenHash, kind, shopId, buyerId, createdAt, expiresAt) VALUES (@h, 'auth', '', @buyerId, @now, @expiresAt)",
            new { h = Hash(token), buyerId, now, expiresAt = now + (long)Ttl.TotalMilliseconds }, tx);
        c.Execute("DELETE FROM session WHERE expiresAt <= @now", new { now }, tx);
        return token;
    }

    /// <summary>
    /// 確かめたアドレスで auth にログインする。前の auth の控え (と、そこから入った店の控え) を消し、アドレスの買う人を作るか引いて、
    /// 新しい auth の控え (30 日) を作る。クッキーに入れるトークンを返す
    /// </summary>
    public string SignInAuth(string email, string? previous)
    {
        var now = Clock.Now();
        return control.Tx((c, tx) =>
        {
            if (!string.IsNullOrEmpty(previous)) EndAuth(c, tx, Hash(previous));
            var buyerId = c.Query<IdRow>("SELECT id AS Id FROM buyer WHERE email = @email", Sql.Args(new { email }), tx).SingleOrDefault()?.Id
                ?? NewBuyer(c, tx, email, now);
            return NewAuth(c, tx, buyerId, now);
        });
    }

    /// <summary>
    /// アドレスの無い買う人にアドレスを書くか、そのアドレスの買う人へまとめる (PR 7 と同じ UPDATE)。どちらかをしたら、
    /// その買う人の控えを種類も端末も問わず全部消し、buyer_consent は今アドレスを知らせる店 (keepShop) のほかを消す
    /// (アドレスの無いときに押した確認や別の端末の控えで、後のアドレスを黙って別の店に見せない。docs/saas.md の「PR 11b」の 4)。
    /// 以後の買う人 (まとめたらまとめ先) を返す。できなければ何も変えずに null
    /// </summary>
    static long? AttachEmail(SqliteConnection c, SqliteTransaction tx, long buyerId, string email, string keepShop)
    {
        long target;
        if (c.Execute("UPDATE buyer SET email = @email WHERE id = @buyerId AND email IS NULL AND mergedInto IS NULL AND NOT EXISTS (SELECT 1 FROM buyer WHERE email = @email)", new { email, buyerId }, tx) == 1)
        {
            target = buyerId;
        }
        else
        {
            if (c.Query<IdRow>("SELECT id AS Id FROM buyer WHERE email = @email AND id != @buyerId", Sql.Args(new { email, buyerId }), tx).SingleOrDefault()?.Id is not { } found) return null;
            if (c.Execute("UPDATE buyer SET mergedInto = @found WHERE id = @buyerId AND email IS NULL AND mergedInto IS NULL", new { found, buyerId }, tx) != 1) return null;
            target = found;
        }
        c.Execute("DELETE FROM session WHERE buyerId = @buyerId", new { buyerId }, tx);
        c.Execute("DELETE FROM buyer_consent WHERE buyerId = @buyerId AND shopId != @keepShop", new { buyerId, keepShop }, tx);
        return target;
    }

    /// <summary>
    /// saas の auth. の買う人の OIDC で通った人 (docs/saas.md の「PR 11b」)。(provider, subject) で buyer_identity を引き、無ければ作る。
    /// linkEmail は §4 の表でつなげるアドレス (Google の確かめたアドレスだけ。ほかは null)。前の auth の控えを消し、新しい auth の控えのトークンを返す
    /// </summary>
    public string SignInAuthOidc(string provider, string subject, string? linkEmail, string? previous, string shopId)
    {
        var now = Clock.Now();
        return control.Tx((c, tx) =>
        {
            if (!string.IsNullOrEmpty(previous)) EndAuth(c, tx, Hash(previous));
            var found = c.Query<IdRow>(
                "SELECT COALESCE(b.mergedInto, b.id) AS Id FROM buyer_identity i JOIN buyer b ON b.id = i.buyerId WHERE i.issuer = @provider AND i.subject = @subject",
                Sql.Args(new { provider, subject }), tx).SingleOrDefault()?.Id;
            long buyerId;
            if (found is not { } existing)
            {
                buyerId = linkEmail is null
                    ? NewBuyer(c, tx, null, now)
                    : c.Query<IdRow>("SELECT id AS Id FROM buyer WHERE email = @email", Sql.Args(new { email = linkEmail }), tx).SingleOrDefault()?.Id ?? NewBuyer(c, tx, linkEmail, now);
                c.Execute("INSERT INTO buyer_identity (issuer, subject, buyerId, createdAt) VALUES (@provider, @subject, @buyerId, @now)", new { provider, subject, buyerId, now }, tx);
            }
            else
            {
                // アドレスのある買う人は替えない (AttachEmail の UPDATE が email IS NULL のときだけ)
                buyerId = linkEmail is null ? existing : AttachEmail(c, tx, existing, linkEmail, shopId) ?? existing;
            }
            return NewAuth(c, tx, buyerId, now);
        });
    }

    /// <summary>
    /// saas のアドレスをつなぐ (b) (docs/saas.md の「PR 11b」)。今の auth の控えが生きていて、買う人が linkBuyerId と同じで、
    /// まだ 10 分のうちのときだけ、確かめたアドレスをつなぐかまとめ、前の auth の控えを消して新しい auth の控えのトークンを返す。満たさなければ何も変えずに null
    /// </summary>
    public string? LinkAuth(string? authToken, long linkBuyerId, string email, string shopId)
    {
        if (string.IsNullOrEmpty(authToken)) return null;
        var now = Clock.Now();
        return control.Tx<string?>((c, tx) =>
        {
            var row = c.Query<AuthRow>(
                """
                SELECT b.id AS BuyerId, b.email AS Email, s.expiresAt AS ExpiresAt, s.createdAt AS CreatedAt FROM session s
                JOIN buyer o ON o.id = s.buyerId JOIN buyer b ON b.id = COALESCE(o.mergedInto, o.id)
                WHERE s.tokenHash = @h AND s.kind = 'auth' AND s.expiresAt > @now
                """, Sql.Args(new { h = Hash(authToken), now }), tx).SingleOrDefault();
            if (row is null || row.BuyerId != linkBuyerId || row.Email is not null || now - row.CreatedAt >= (long)LinkWindow.TotalMilliseconds) return null;
            if (AttachEmail(c, tx, linkBuyerId, email, shopId) is not { } target) return null;
            // 今の控えは AttachEmail が消している (その買う人の控えは全部)。念のため、そこから入った店の控えも消す
            EndAuth(c, tx, Hash(authToken));
            return NewAuth(c, tx, target, now);
        });
    }

    /// <summary>生きている auth の控え (アドレスの無い買う人も)</summary>
    public AuthSession? FindAuth(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        using var c = control.Open();
        var row = c.QuerySingleOrDefault<AuthRow>(
            $"""
            SELECT b.id AS BuyerId, b.email AS Email, s.expiresAt AS ExpiresAt, s.createdAt AS CreatedAt, {ProviderOf} AS Provider FROM session s
            JOIN buyer o ON o.id = s.buyerId JOIN buyer b ON b.id = COALESCE(o.mergedInto, o.id)
            WHERE s.tokenHash = @h AND s.kind = 'auth' AND s.expiresAt > @now
            """, Sql.Args(new { h = Hash(token), now = Clock.Now() }));
        return row is null ? null : new AuthSession(row.BuyerId, row.Email, Hash(token), row.ExpiresAt, row.CreatedAt, row.Provider);
    }

    /// <summary>その買う人が、その店にアドレスを知らせることを確かめたか</summary>
    public bool HasConsent(long buyerId, string shopId)
    {
        using var c = control.Open();
        return c.ExecuteScalar<long>("SELECT COUNT(*) FROM buyer_consent WHERE buyerId = @buyerId AND shopId = @shopId", Sql.Args(new { buyerId, shopId })) > 0;
    }

    /// <summary>
    /// 店へ渡す券を出す (60 秒・1 回きり・DB にはハッシュ)。初めての店なら buyer_consent も書く (呼ぶのは本人が確かめたときだけ)。
    /// handoffHash は店のクッキーのハッシュ、auth は出したときの auth の控え。
    /// 同じトランザクションで auth の控えが生きているときだけ書き、消えていれば何も書かずに null (別の端末でアドレスをつないで控えと確認を消したあとに、
    /// 確認が残らないため。docs/saas.md の「PR 11b」の 5)
    /// </summary>
    public string? IssueTicket(string shopId, string handoffHash, AuthSession auth, bool consent)
    {
        var token = Rand.Token();
        var now = Clock.Now();
        return control.Tx<string?>((c, tx) =>
        {
            var alive = c.ExecuteScalar<long>(
                """
                SELECT COUNT(*) FROM session s JOIN buyer o ON o.id = s.buyerId
                WHERE s.tokenHash = @h AND s.kind = 'auth' AND s.expiresAt > @now AND COALESCE(o.mergedInto, o.id) = @buyerId
                """, Sql.Args(new { h = auth.Hash, now, buyerId = auth.BuyerId }), tx);
            if (alive == 0) return null;
            if (consent)
                c.Execute("INSERT INTO buyer_consent (buyerId, shopId, createdAt) VALUES (@buyerId, @shopId, @now) ON CONFLICT DO NOTHING", new { buyerId = auth.BuyerId, shopId, now }, tx);
            c.Execute("DELETE FROM login_ticket WHERE expiresAt <= @now", new { now }, tx);
            c.Execute(
                "INSERT INTO login_ticket (tokenHash, kind, shopId, bindHash, userId, expiresAt, authHash) VALUES (@h, 'buyer', @shopId, @handoffHash, @buyerId, @expiresAt, @authHash)",
                new { h = Hash(token), shopId, handoffHash, buyerId = auth.BuyerId, expiresAt = now + (long)Admins.TicketTtl.TotalMilliseconds, authHash = auth.Hash }, tx);
            return token;
        });
    }

    /// <summary>
    /// 店で券を使う。先に 1 本の DELETE … RETURNING で消してから確かめる (外れた券も二度と使えない)。
    /// 期限内・今の店・種類 buyer・bind のクッキーのハッシュが合い、出どころの auth の控えが生きているときだけ、
    /// 店の控え (期限は 30 日と auth の控えの早いほう) を作り、provision_log に書いてトークンを返す
    /// </summary>
    public string? Redeem(string? ticket, string shopId, string? bind)
    {
        if (string.IsNullOrEmpty(ticket)) return null;
        var now = Clock.Now();
        return control.Tx((c, tx) =>
        {
            var row = c.Query<TicketRow>(
                "DELETE FROM login_ticket WHERE tokenHash = @h RETURNING kind AS Kind, shopId AS ShopId, bindHash AS BindHash, userId AS UserId, expiresAt AS ExpiresAt, authHash AS AuthHash",
                Sql.Args(new { h = Hash(ticket) }), tx).SingleOrDefault();
            if (row is null || row.ExpiresAt <= now || row.Kind != TicketKind || row.ShopId != shopId || row.AuthHash is null) return null;
            if (string.IsNullOrEmpty(bind) || !FixedEquals(row.BindHash, Hash(bind))) return null;
            var authExpires = c.ExecuteScalar<long?>("SELECT expiresAt FROM session WHERE tokenHash = @h AND kind = 'auth' AND expiresAt > @now", Sql.Args(new { h = row.AuthHash, now }), tx);
            if (authExpires is null) return null;
            var token = Rand.Token();
            c.Execute(
                "INSERT INTO session (tokenHash, kind, shopId, buyerId, createdAt, expiresAt, authHash) VALUES (@h, 'buyer', @shopId, @buyerId, @now, @expiresAt, @authHash)",
                new { h = Hash(token), shopId, buyerId = row.UserId, now, expiresAt = Math.Min(now + (long)Ttl.TotalMilliseconds, authExpires.Value), authHash = row.AuthHash }, tx);
            c.Execute("DELETE FROM provision_log WHERE createdAt <= @old", new { old = now - ProvisionKeep }, tx);
            c.Execute("INSERT INTO provision_log (buyerId, shopId, createdAt) VALUES (@buyerId, @shopId, @now)", new { buyerId = row.UserId, shopId, now }, tx);
            return token;
        });
    }

    sealed class AuthRow
    {
        public long BuyerId { get; set; }
        public string? Email { get; set; }
        public long ExpiresAt { get; set; }
        public long CreatedAt { get; set; }
        public string? Provider { get; set; }
    }

    sealed class TicketRow
    {
        public string Kind { get; set; } = "";
        public string ShopId { get; set; } = "";
        public string BindHash { get; set; } = "";
        public long UserId { get; set; }
        public long ExpiresAt { get; set; }
        public string? AuthHash { get; set; }
    }

    sealed class ChallengeRow
    {
        public string Id { get; set; } = "";
        public string Email { get; set; } = "";
        public string BindHash { get; set; } = "";
        public string? CodeHash { get; set; }
        public long? LinkBuyerId { get; set; }
        public string? ShopId { get; set; }
        public string? HandoffHash { get; set; }
    }

    sealed class IdRow
    {
        public long Id { get; set; }
    }

    sealed class KeyRow
    {
        public string Key { get; set; } = "";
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

    /// <summary>
    /// saas の買う人のログイン (docs/saas.md の「PR 11a」)。Turnstile があるときだけ開き、control の DB は店と同じもの。
    /// auth のメールはプラットフォームから送る (SES。docs/saas.md の「PR 16」)
    /// </summary>
    public static IServiceCollection AddSaasBuyerLogin(this IServiceCollection services, SaasConfig saas, TurnstileConfig? turnstile, string? ipHeader, params AdminIdp?[] idps)
    {
        services.AddSingleton(new BuyerLoginConfig(turnstile is not null, saas.ControlPath, ipHeader));
        // 買う人の Google・Microsoft は、買う人のログインが開いているときだけ (docs/saas.md の「PR 11b」)
        services.AddBuyerIdps(saas, turnstile is null ? [] : [.. idps.OfType<AdminIdp>()]);
        if (turnstile is null) return services;
        services.AddSingleton(sp => ((Shops)sp.GetRequiredService<IShopResolver>()).Buyers);
        // 長く動いても Cloudflare の DNS の変更を拾うよう、つなぎ直す
        services.AddSingleton(sp => new Turnstile(turnstile, new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }), saas.AuthHost, sp.GetRequiredService<ILogger<Turnstile>>()));
        services.AddKeyedSingleton<IMailSender>(PlatformMail.Key, (sp, _) => new PlatformMail(saas, sp.GetRequiredService<ILogger<PlatformMail>>()));
        return services;
    }
}

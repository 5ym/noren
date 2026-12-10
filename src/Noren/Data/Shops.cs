using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Noren.Data;

/// <summary>
/// saas の設定 (docs/saas.md の「PR 8」)。NOREN_MODE が無いか single なら null (今のまま)。
/// saas は SAAS_BASE_DOMAIN が要り、店ごとに分けていない設定 (<see cref="Unsplit"/>) があれば起動しない。
/// </summary>
public sealed partial record SaasConfig(string BaseDomain, string ControlPath, string ShopsDir)
{
    /// <summary>店ごとに分けていない設定。saas では受けない (それぞれを店ごとにする PR で開ける)</summary>
    public static readonly IReadOnlyList<string> Unsplit =
    [
        "PUBLIC_URL", "OIDC_ISSUER", "BUYER_LOGIN", "BUYER_OIDC_ISSUER",
        "SQUARE_APPLICATION_ID", "SQUARE_CALLBACK_URL", "MAIL_FROM", "SHOP_MAIL_TO", "NOTIFY_WEBHOOK_URL",
    ];

    /// <summary>メールの送信ドメイン (MAIL_FROM_DOMAIN。docs/saas.md の「PR 16」)。店のメールは noreply@ここ、ログインのメールは noreply@login.ここ</summary>
    public string MailFromDomain { get; init; } = "mail.invalid";

    /// <summary>表示名に出すサービスの名前 (SERVICE_NAME)。店のメールは「店の名前 (via ここ)」</summary>
    public string ServiceName { get; init; } = "noren";

    /// <summary>手元と e2e (SAAS_BASE_DOMAIN の host が localhost)。偽の相手や平文の SMTP を受けるのはここだけ</summary>
    public bool Local => BaseDomain.Split(':')[0] == "localhost";

    /// <summary>host か host:port。小文字で、スキーム・パス・末尾の点は無い</summary>
    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)*(?::[0-9]{1,5})?\z")]
    private static partial Regex DomainShape();

    /// <summary>店の origin のスキーム。手元と e2e の localhost だけ http</summary>
    public string Scheme => Local ? "http" : "https";

    /// <summary>ログインの窓口の Host (port 込み)。IdP とのやり取りはここだけ (docs/saas.md の「PR 10a」)</summary>
    public string AuthHost => "auth." + BaseDomain;

    /// <summary>ログインの窓口の origin。IdP の戻り先はここから組む</summary>
    public string AuthOrigin => $"{Scheme}://{AuthHost}";

    /// <summary>プラットフォームの管理者の画面の Host (port 込み。docs/saas.md の「PR 12b」)</summary>
    public string AppHost => "app." + BaseDomain;

    /// <summary>プラットフォームの管理者の画面の origin</summary>
    public string AppOrigin => $"{Scheme}://{AppHost}";

    /// <summary>Stripe の Webhook の Host (port 込み。docs/saas.md の「PR 13」)</summary>
    public string ApiHost => "api." + BaseDomain;

    /// <summary>プラットフォームの管理者 (PLATFORM_ADMINS の &lt;provider&gt;:&lt;subject&gt;)。空なら誰も入れない (app. は開くが、ログインはみな 403)</summary>
    public IReadOnlySet<string> PlatformAdmins { get; init; } = new HashSet<string>();

    /// <summary>
    /// プラットフォームの手数料 (PLATFORM_FEE_PERCENT を整数の万分率にしたもの。docs/saas.md の「PR 13」)。
    /// STRIPE_SECRET_KEY があるときだけ要る。無ければ null (決済が無いので使わない)
    /// </summary>
    public long? FeeBp { get; init; }

    /// <summary>
    /// 手数料の請求書の登録番号の税 ID (STRIPE_INVOICE_TAX_ID、txi_…) と税率 (STRIPE_INVOICE_TAX_RATE、txr_…。docs/saas.md の「PR 15b」)。
    /// 2 つとも無ければ null で、請求書を出さない
    /// </summary>
    public (string TaxId, string TaxRate)? FeeInvoice { get; init; }

    /// <summary>店ごとの、手数料の無い注文の月 (日本時間) のアドレスの数の上限 (SHOP_FREE_BUYERS_PER_MONTH、既定 1000。docs/saas.md の「PR 17c」)</summary>
    public int FreeBuyersPerMonth { get; init; } = 1000;

    /// <summary>店ごとのファイル (送るファイルと画像) の合計の上限のバイト数 (SHOP_STORAGE_MB、既定 1024 MB)</summary>
    public long StorageBytes { get; init; } = 1024L * 1024 * 1024;

    /// <summary>上限の正の整数の設定を読む。無ければ既定、形が違えば起動しない</summary>
    public static int PositiveInt(string? value, string name, int fallback)
    {
        if (value is null) return fallback;
        if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) || n <= 0)
            throw new InvalidOperationException($"{name} は正の整数です: {value}");
        return n;
    }

    [GeneratedRegex(@"^txi_[A-Za-z0-9]{1,64}\z")]
    private static partial Regex TaxIdShape();

    [GeneratedRegex(@"^txr_[A-Za-z0-9]{1,64}\z")]
    private static partial Regex TaxRateShape();

    /// <summary>STRIPE_INVOICE_TAX_ID と STRIPE_INVOICE_TAX_RATE を読む。片方だけ・形が違えば起動しない</summary>
    public static (string, string)? ParseFeeInvoice(string? taxId, string? taxRate)
    {
        if (taxId is null && taxRate is null) return null;
        if (taxId is null || !TaxIdShape().IsMatch(taxId) || taxRate is null || !TaxRateShape().IsMatch(taxRate))
            throw new InvalidOperationException("STRIPE_INVOICE_TAX_ID (登録番号の税 ID、txi_…) と STRIPE_INVOICE_TAX_RATE (消費税の税率、txr_…) は 2 つとも入れます");
        return (taxId, taxRate);
    }

    [GeneratedRegex(@"^(?:0|[1-9][0-9]?)(?:\.([0-9]{1,2}))?\z")]
    private static partial Regex PercentShape();

    /// <summary>「0 以上 100 未満、小数 2 桁まで」の百分率を、浮動小数を通さずに万分率にする。形が違えば null</summary>
    public static long? ParseFeePercent(string? value)
    {
        if (value is null || PercentShape().Match(value) is not { Success: true } m) return null;
        var whole = long.Parse(value.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture);
        var frac = m.Groups[1].Success ? long.Parse(m.Groups[1].Value.PadRight(2, '0'), System.Globalization.CultureInfo.InvariantCulture) : 0;
        return whole * 100 + frac;
    }

    public static SaasConfig? FromEnvironment() => From(Env.Get);

    public static SaasConfig? From(Func<string, string?> env)
    {
        switch (env("NOREN_MODE"))
        {
            case null or "single":
                return null;
            case "saas":
                break;
            case var other:
                throw new InvalidOperationException($"NOREN_MODE は single か saas です: {other}");
        }
        var domain = env("SAAS_BASE_DOMAIN") ?? throw new InvalidOperationException("NOREN_MODE=saas には SAAS_BASE_DOMAIN が要ります");
        if (!DomainShape().IsMatch(domain))
            throw new InvalidOperationException($"SAAS_BASE_DOMAIN は小文字の host か host:port です (スキーム・パス・末尾の点は付けない): {domain}");
        var set = Unsplit.Where(n => env(n) is not null).ToList();
        if (set.Count > 0)
            throw new InvalidOperationException($"NOREN_MODE=saas では、店ごとに分けていない設定を使えません: {string.Join(", ", set)}");
        long? fee = null;
        if (env("STRIPE_SECRET_KEY") is not null)
            fee = ParseFeePercent(env("PLATFORM_FEE_PERCENT"))
                ?? throw new InvalidOperationException("NOREN_MODE=saas で STRIPE_SECRET_KEY を入れるときは、PLATFORM_FEE_PERCENT (手数料の百分率。0 以上 100 未満、小数 2 桁まで。12.5 など) が要ります");
        var dataDir = Path.GetDirectoryName(Path.GetFullPath(env("DB_PATH") ?? "data/noren.db"))!;
        var config = new SaasConfig(domain, env("CONTROL_DB_PATH") ?? Path.Combine(dataDir, "control.db"), env("SHOPS_DIR") ?? Path.Combine(dataDir, "shops"))
        {
            PlatformAdmins = Platform.ParseAdmins(env("PLATFORM_ADMINS")),
            FeeBp = fee,
            FeeInvoice = ParseFeeInvoice(env("STRIPE_INVOICE_TAX_ID"), env("STRIPE_INVOICE_TAX_RATE")),
            FreeBuyersPerMonth = PositiveInt(env("SHOP_FREE_BUYERS_PER_MONTH"), "SHOP_FREE_BUYERS_PER_MONTH", 1000),
            StorageBytes = PositiveInt(env("SHOP_STORAGE_MB"), "SHOP_STORAGE_MB", 1024) * 1024L * 1024,
        };
        // 偽の Stripe の向き先は手元と e2e だけ (本番に残ると、Webhook で取り直す決済を偽れる。ほかの偽の相手と同じ縛り)
        if (env("STRIPE_API_URL") is not null && !config.Local)
            throw new InvalidOperationException("NOREN_MODE=saas の STRIPE_API_URL は SAAS_BASE_DOMAIN が localhost のときだけ使えます");
        return config with { MailFromDomain = MailDomain(env, config), ServiceName = Service(env("SERVICE_NAME")) };
    }

    /// <summary>MAIL_FROM_DOMAIN と SMTP_* を確かめる (docs/saas.md の「PR 16」)</summary>
    static string MailDomain(Func<string, string?> env, SaasConfig config)
    {
        var mail = env("MAIL_FROM_DOMAIN") ?? throw new InvalidOperationException("NOREN_MODE=saas には MAIL_FROM_DOMAIN (メールの送信ドメイン) が要ります");
        var baseHost = config.BaseDomain.Split(':')[0];
        if (!DomainShape().IsMatch(mail) || mail.Contains(':', StringComparison.Ordinal))
            throw new InvalidOperationException($"MAIL_FROM_DOMAIN は小文字の host です (port・スキーム・末尾の点は付けない): {mail}");
        if (mail == baseHost || mail.EndsWith("." + baseHost, StringComparison.Ordinal))
            throw new InvalidOperationException($"MAIL_FROM_DOMAIN は SAAS_BASE_DOMAIN と同じでもその下でもないドメインにします (店の host と紛れないため): {mail}");
        if (config.Local) return mail;
        foreach (var name in new[] { "SMTP_HOST", "SMTP_USER", "SMTP_PASSWORD" })
            if (string.IsNullOrEmpty(env(name))) throw new InvalidOperationException($"NOREN_MODE=saas には {name} (Amazon SES の SMTP) が要ります");
        if (env("SMTP_STARTTLS") == "false")
            throw new InvalidOperationException("NOREN_MODE=saas では SMTP_STARTTLS=false を使えません (SES の鍵を平文で送らない)");
        if (env("SMTP_PORT") is { } port && port is not ("587" or "465"))
            throw new InvalidOperationException($"NOREN_MODE=saas の SMTP_PORT は 587 (STARTTLS) か 465 (最初から TLS) です: {port}");
        return mail;
    }

    /// <summary>SERVICE_NAME は 1〜64 文字で、制御文字は無い</summary>
    static string Service(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64 || name.Any(char.IsControl))
            throw new InvalidOperationException("NOREN_MODE=saas には SERVICE_NAME (メールの表示名に出すサービスの名前。1〜64 文字) が要ります");
        return name;
    }
}

/// <summary>
/// saas の店 (docs/saas.md の「PR 8」)。表は control の DB の shop と shop_slug。
/// 店は SHOPS_DIR/&lt;id&gt;/ に DB とファイルを持ち、Host の slug で引く。一度使った slug は別の店に渡さない。
/// </summary>
public sealed partial class Shops(Db control, SaasConfig config, ILogger<Shops> log) : IShopResolver
{
    /// <summary>店の slug にしない名前 (プラットフォームの Host)</summary>
    public static readonly IReadOnlySet<string> Reserved = new HashSet<string>(StringComparer.Ordinal)
    {
        "www", "app", "auth", "account", "admin", "api", "mail", "static",
    };

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,30}[a-z0-9])?\z")]
    private static partial Regex SlugShape();

    [GeneratedRegex(@"^[0-9a-f]{32}\z")]
    private static partial Regex IdShape();

    /// <summary>店の slug に使える形か。xn-- (と、ほかの -- ) は断る</summary>
    public static bool ValidSlug(string? slug) =>
        slug is not null && SlugShape().IsMatch(slug) && !slug.Contains("--", StringComparison.Ordinal) && !Reserved.Contains(slug);

    /// <summary>control の DB を開き (版の移行もここで 1 回)、店を引けるようにする</summary>
    public static Shops Open(SaasConfig config, ILogger<Shops> log) => new(new Db(config.ControlPath, Migrations.Control), config, log);

    /// <summary>control の DB (取り込み。docs/saas.md の「PR 19」)</summary>
    internal Db Control => control;

    /// <summary>店の管理者 (同じ control の DB)</summary>
    public Admins Admins { get; } = new(control);

    /// <summary>買う人 (同じ control の DB。docs/saas.md の「PR 11a」)</summary>
    public Buyers Buyers { get; } = new(control);

    /// <summary>プラットフォームの管理者 (同じ control の DB。docs/saas.md の「PR 12b」)</summary>
    public Platform Platform { get; } = new(control, config.PlatformAdmins);

    /// <summary>報告・問い合わせ (同じ control の DB。docs/saas.md の「PR 17a」)</summary>
    public Reports Reports { get; } = new(control);

    /// <summary>店の独自ドメイン (同じ control の DB。docs/saas.md の「PR 18」)</summary>
    public Domains Domains { get; } = new(control);

    /// <summary>slug (古いものも) の店の id と今の正式な slug。知らない slug は null</summary>
    public (string Id, string Slug)? BySlug(string? slug)
    {
        if (!ValidSlug(slug)) return null;
        using var c = control.Open();
        var row = c.Query<ShopRow>(
            "SELECT s.id AS Id, s.slug AS Slug FROM shop_slug x JOIN shop s ON s.id = x.shopId WHERE x.slug = @slug", Sql.Args(new { slug })).SingleOrDefault();
        return row is null ? null : (row.Id, row.Slug);
    }

    /// <summary>店の DB はプロセスで 1 つを使い回す (版の移行は初めて開いたときに 1 回)</summary>
    readonly ConcurrentDictionary<string, Lazy<Db>> dbs = new(StringComparer.Ordinal);

    /// <summary>店の正式な origin。Host からでなく control の slug から組む</summary>
    public string Origin(string slug) => Origin(slug, null);

    /// <summary>
    /// 店の正式な origin (ここだけで組む。docs/saas.md の「PR 18」)。正式なドメインがあればそれ、無ければサブドメイン。
    /// 手元と e2e のドメインは SAAS_BASE_DOMAIN の port を付ける
    /// </summary>
    public string Origin(string slug, string? domain) =>
        domain is null ? $"{config.Scheme}://{slug}.{config.BaseDomain}" : $"{config.Scheme}://{domain}{Port}";

    string Port => config.BaseDomain.IndexOf(':') is var i and >= 0 ? config.BaseDomain[i..] : "";

    /// <summary>店を作り、id を返す。slug の形が違う・もう使われていれば ShopException</summary>
    public string Create(string slug) => control.Tx((c, tx) => CreateIn(c, tx, slug));

    /// <summary>店を作る (呼ぶ側のトランザクションの中で。プラットフォームの管理者の「新しい店」が招待と記録を同じトランザクションで書く)</summary>
    internal static string CreateIn(SqliteConnection c, SqliteTransaction tx, string slug)
    {
        if (!ValidSlug(slug)) throw new ShopException($"その slug は使えません: {slug}");
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var now = Clock.Now();
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM shop_slug WHERE slug = @slug", Sql.Args(new { slug }), tx) > 0)
            throw new ShopException($"その slug はもう使われています: {slug}");
        c.Execute("INSERT INTO shop (id, slug, createdAt) VALUES (@id, @slug, @now)", new { id, slug, now }, tx);
        c.Execute("INSERT INTO shop_slug (slug, shopId, createdAt) VALUES (@slug, @id, @now)", new { slug, id, now }, tx);
        return id;
    }

    /// <summary>店の slug を替える。古い slug は残り、正式な slug へ 301 する。別の店が使った slug は断る (自分の古い slug には戻れる)</summary>
    public void Rename(string id, string slug)
    {
        if (!ValidSlug(slug)) throw new ShopException($"その slug は使えません: {slug}");
        var now = Clock.Now();
        control.Tx((c, tx) =>
        {
            var owner = c.ExecuteScalar<string?>("SELECT shopId FROM shop_slug WHERE slug = @slug", Sql.Args(new { slug }), tx);
            if (owner is not null && owner != id) throw new ShopException($"その slug はもう使われています: {slug}");
            if (c.Execute("UPDATE shop SET slug = @slug WHERE id = @id", new { slug, id }, tx) != 1) throw new ShopException("店が見つかりません");
            if (owner is null) c.Execute("INSERT INTO shop_slug (slug, shopId, createdAt) VALUES (@slug, @id, @now)", new { slug, id, now }, tx);
        });
    }

    /// <summary>店の id から、control の slug で組んだ正式な origin。知らない店は null</summary>
    public string? OriginOf(string? shopId)
    {
        if (string.IsNullOrEmpty(shopId)) return null;
        using var c = control.Open();
        return c.Query<ShopRow>("SELECT id AS Id, slug AS Slug, domain AS Domain FROM shop WHERE id = @shopId", Sql.Args(new { shopId })).SingleOrDefault() is { } row ? Origin(row.Slug, row.Domain) : null;
    }

    /// <summary>
    /// 店の連結アカウントを足す (docs/saas.md の「PR 13」)。行は消さず、店の今のアカウントは一番新しい行。
    /// 入れるのはプラットフォームが作った id だけ (店の owner が作る道は Admins.AddStripeAccount。これはテストと e2e の種)
    /// </summary>
    public void AddStripeAccount(string shopId, string accountId)
    {
        using var c = control.Open();
        c.Execute("INSERT INTO stripe_account (id, shopId, createdAt) VALUES (@accountId, @shopId, @now)", new { accountId, shopId, now = Clock.Now() });
    }

    /// <summary>プラットフォームの手数料の万分率 (キーが無ければ 0。決済が無いので使わない)</summary>
    public long FeeBp => config.FeeBp ?? 0;

    /// <summary>saas の設定 (メールの差出人を組む。docs/saas.md の「PR 16」)</summary>
    public SaasConfig Config => config;

    /// <summary>店の今の連結アカウント (最後に入れた行。行は消さないので rowid は増えるだけ)。無ければ null</summary>
    public string? StripeAccountOf(string shopId)
    {
        using var c = control.Open();
        return c.ExecuteScalar<string?>(
            "SELECT id FROM stripe_account WHERE shopId = @shopId ORDER BY rowid DESC LIMIT 1", Sql.Args(new { shopId }));
    }

    /// <summary>連結アカウントの店 (古いアカウントも)。知らないアカウントは null</summary>
    public string? ShopOfStripeAccount(string accountId)
    {
        using var c = control.Open();
        return c.ExecuteScalar<string?>("SELECT shopId FROM stripe_account WHERE id = @accountId", Sql.Args(new { accountId }));
    }

    /// <summary>店の全部の連結アカウント (替えた前のものも。古い順)。手数料の請求書を店に見せる (docs/saas.md の「PR 15b」)</summary>
    public List<string> StripeAccountsOf(string shopId)
    {
        using var c = control.Open();
        return c.Query<TextRow>("SELECT id AS Value FROM stripe_account WHERE shopId = @shopId ORDER BY rowid", Sql.Args(new { shopId })).Select(r => r.Value).ToList();
    }

    /// <summary>noren が作った全部の連結アカウントと、行を入れた時刻 (ミリ秒)。手数料の請求書を出す相手</summary>
    public List<(string Id, long CreatedAt)> AllStripeAccounts()
    {
        using var c = control.Open();
        return c.Query<AccountRow>("SELECT id AS Id, createdAt AS CreatedAt FROM stripe_account ORDER BY rowid").Select(r => (r.Id, r.CreatedAt)).ToList();
    }

    /// <summary>手数料の請求書を出し終えた (アカウント, 月 yyyy-MM)。本番とテストのキーで別</summary>
    public HashSet<(string Account, string Month)> FeeInvoicesDone(bool live)
    {
        using var c = control.Open();
        return c.Query<AccountMonthRow>("SELECT account AS Account, month AS Month FROM fee_invoice WHERE live = @live", Sql.Args(new { live = live ? 1 : 0 }))
            .Select(r => (r.Account, r.Month)).ToHashSet();
    }

    /// <summary>(アカウント, 月) を済みにする (重なった 2 つのプロセスが書いても 1 行)</summary>
    public void MarkFeeInvoiceDone(string account, string month, bool live)
    {
        using var c = control.Open();
        c.Execute("INSERT OR IGNORE INTO fee_invoice (account, month, live, doneAt) VALUES (@account, @month, @live, @now)",
            new { account, month, live = live ? 1 : 0, now = Clock.Now() });
    }

    public ShopLookup Find(HttpRequest request) =>
        Find(request.Host.Value ?? "", request.Path.ToUriComponent() + request.QueryString.ToUriComponent());

    /// <summary>
    /// Host から店を引く。&lt;slug&gt;.&lt;SAAS_BASE_DOMAIN&gt; (小文字にし、port 込み) か、店の確かめた独自ドメイン (port を外す。docs/saas.md の「PR 18」) のときだけ。
    /// 正式でない Host (古い slug・正式なドメインのある店のサブドメイン・前の正式なドメイン) は正式な origin へ (パスとクエリを保つ)。知らない Host は店にしない
    /// </summary>
    public ShopLookup Find(string host, string pathAndQuery)
    {
        var h = host.ToLowerInvariant();
        var suffix = "." + config.BaseDomain;
        using var c = control.Open();
        ShopRow? row;
        if (h.EndsWith(suffix, StringComparison.Ordinal) && h[..^suffix.Length] is var label && ValidSlug(label))
        {
            row = c.Query<ShopRow>(
                "SELECT s.id AS Id, s.slug AS Slug, s.domain AS Domain, s.pausedAt IS NOT NULL AS Paused FROM shop_slug x JOIN shop s ON s.id = x.shopId WHERE x.slug = @label",
                Sql.Args(new { label })).SingleOrDefault();
            if (row is null) return default;
            if (row.Slug != label || row.Domain is not null) return new(null, Origin(row.Slug, row.Domain) + pathAndQuery);
        }
        else
        {
            var name = h.Split(':')[0];
            if (!Domains.ValidName(name)) return default;
            row = c.Query<ShopRow>(
                "SELECT s.id AS Id, s.slug AS Slug, s.domain AS Domain, s.pausedAt IS NOT NULL AS Paused FROM shop_domain d JOIN shop s ON s.id = d.shopId WHERE d.hostname = @name AND d.verifiedAt IS NOT NULL",
                Sql.Args(new { name })).SingleOrDefault();
            if (row is null) return default;
            if (row.Domain != name) return new(null, Origin(row.Slug, row.Domain) + pathAndQuery);
        }
        return new(OpenShop(row.Id, row.Slug, row.Domain, row.Paused), null);
    }

    public ShopContext ForBackground(string shopId, string reason)
    {
        log.LogInformation("店 {ShopId} をリクエストの外で開きます: {Reason}", shopId, reason);
        using var c = control.Open();
        var row = c.Query<ShopRow>("SELECT id AS Id, slug AS Slug, domain AS Domain FROM shop WHERE id = @shopId", Sql.Args(new { shopId })).SingleOrDefault()
            ?? throw new ShopException($"店が見つかりません: {shopId}");
        return OpenShop(shopId, row.Slug, row.Domain);
    }

    ShopContext OpenShop(string id, string slug, string? domain, bool paused = false)
    {
        // 開くのに失敗した (版の移行が待ちで落ちたなど) ときは覚えず、次のリクエストで開き直す (PublicationOnly)
        // id は control の行から来るが、パスに使う前に形を確かめる (SHOPS_DIR の外を指させない)
        if (!IdShape().IsMatch(id)) throw new ShopException($"店の id の形が違います: {id}");
        var dir = Path.Combine(config.ShopsDir, id);
        var db = dbs.GetOrAdd(id, _ => new Lazy<Db>(() => new Db(Path.Combine(dir, "noren.db")), LazyThreadSafetyMode.PublicationOnly)).Value;
        return new ShopContext(id, db, Path.Combine(dir, "products"), Origin(slug, domain), slug, paused);
    }

    sealed class ShopRow
    {
        public string Id { get; set; } = "";
        public string Slug { get; set; } = "";
        public bool Paused { get; set; }
        public string? Domain { get; set; }
    }
}

/// <summary>店を作る・引くときの失敗</summary>
public sealed class ShopException(string message) : Exception(message);

/// <summary>文字列 1 列の行</summary>
sealed class TextRow
{
    public string Value { get; set; } = "";
}

sealed class AccountRow
{
    public string Id { get; set; } = "";
    public long CreatedAt { get; set; }
}

sealed class AccountMonthRow
{
    public string Account { get; set; } = "";
    public string Month { get; set; } = "";
}

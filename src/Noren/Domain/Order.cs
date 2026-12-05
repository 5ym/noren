using System.Text.RegularExpressions;

namespace Noren.Domain;

/// <summary>
/// 注文の状態。
///   open    … Checkout の決済画面を開いたところ (まだ払っていない)
///   pending … 入金待ち (コンビニ払い・銀行振込、Square の会計待ち)
///   unpaid  … 当日払いの予約。会場で現金を受けたら paid になる
///   paid    … 支払い済み (無料の申し込みも含む)
///   failed  … 入金されずに終わった (コンビニの払込期限切れなど)
///   expired … 決済画面のまま失効した
///   refunded … 全額を返金した (店が Stripe のダッシュボードで返したものを Webhook で知る)
/// </summary>
public static class Status
{
    public const string Open = "open";
    public const string Pending = "pending";
    public const string Unpaid = "unpaid";
    public const string Paid = "paid";
    public const string Failed = "failed";
    public const string Expired = "expired";
    public const string Refunded = "refunded";

    public static string Label(string s) => s switch
    {
        Open => "決済前",
        Pending => "入金待ち",
        Unpaid => "当日払い・未払い",
        Paid => "支払い済み",
        Failed => "未入金で終了",
        Expired => "失効",
        Refunded => "返金済み",
        _ => s,
    };

    /// <summary>バッジの色。注意 (warn)・成功 (ok)・既定 (空)</summary>
    public static string Tone(string s) => s switch
    {
        Pending or Unpaid => "warn",
        Paid => "ok",
        _ => "",
    };
}

/// <summary>不審請求 (Stripe の dispute) の状態の表示。status をそのまま持つので、ここに無い値も来る</summary>
public static class Dispute
{
    public static string Label(string s) => s switch
    {
        "warning_needs_response" or "warning_under_review" => "問い合わせ",
        "needs_response" => "要対応",
        "under_review" => "審査中",
        "won" => "店の勝ち",
        "lost" => "店の負け",
        "warning_closed" => "終了",
        _ => s,
    };
}

/// <summary>注文の要対応の印。お金は Stripe で受けたが、照らし合わせが合わず状態を進めなかった</summary>
public static class Problem
{
    /// <summary>金額か通貨が注文と違う決済 (こちらで作っていない Checkout)。店がダッシュボードで確かめて返す</summary>
    public const string AmountMismatch = "amount_mismatch";

    public static string Label(string p) => p switch
    {
        AmountMismatch => "要対応: 金額の合わない決済",
        _ => "要対応: " + p,
    };
}

/// <summary>online … 客が自分で買った (Checkout・予約)。counter … スタッフが会場で売った</summary>
public static class Channel
{
    public const string Online = "online";
    public const string Counter = "counter";
}

public static class Method
{
    /// <summary>
    /// 支払い方法の表示。Stripe のもの (card / konbini / customer_balance …) は
    /// payment_method_types[0] をそのまま入れるので、ここに無い値も来る。
    /// </summary>
    public static string Label(string m) => m switch
    {
        "stripe" => "Stripe",
        "card" => "カード",
        "konbini" => "コンビニ",
        "customer_balance" => "銀行振込",
        "link" => "Link",
        "paypay" => "PayPay",
        "cash" => "現金",
        "square" => "Square",
        "free" => "無料",
        _ => m,
    };
}

/// <summary>注文の 1 行。商品名と種類名は注文したときのものを写して持つ (あとで消されても読める)</summary>
public sealed record OrderItem
{
    public long Id { get; init; }
    public long PurchaseId { get; init; }
    public required string ProductSlug { get; init; }
    public required string ProductName { get; init; }
    public required string Kind { get; init; }
    public long? VariantId { get; init; }
    public string? VariantName { get; init; }
    public long Price { get; init; }
    public long Count { get; init; }

    public string Label => VariantName is { Length: > 0 } v ? $"{ProductName}({v})" : ProductName;
}

public sealed record Order
{
    public long Id { get; init; }
    /// <summary>客に送るリンクの鍵 (/orders/&lt;token&gt;)。知っている人だけが注文を見られる</summary>
    public required string Token { get; init; }
    /// <summary>受け取り・入場の QR に入れる番号。スタッフが読む</summary>
    public required string Code { get; init; }
    public required string Channel { get; init; }
    public required string Method { get; init; }
    public required string Status { get; init; }
    public string? SessionId { get; init; }
    public string? Email { get; init; }
    public string? Name { get; init; }
    public long Amount { get; init; }
    public long CreatedAt { get; init; }
    public long? PaidAt { get; init; }
    /// <summary>支払い期限 (ms)。コンビニ払いで分かるときだけ</summary>
    public long? ExpiresAt { get; init; }
    public long? MailedAt { get; init; }
    /// <summary>会場で渡した (物販は受け取り、チケットは入場) とき</summary>
    public long? HandedAt { get; init; }
    public string? HandedBy { get; init; }
    /// <summary>Stripe の PaymentIntent。返金と不審請求のイベントは Session ID を持たないので、これで注文を引く</summary>
    public string? PaymentIntentId { get; init; }
    /// <summary>返した額の合計 (円)。全額なら状態は refunded、一部なら paid のまま</summary>
    public long RefundedAmount { get; init; }
    /// <summary>不審請求 (Stripe の dispute の状態。無ければ null)</summary>
    public string? Dispute { get; init; }
    /// <summary>要対応の印 (Problem)。無ければ null</summary>
    public string? Problem { get; init; }
    public IReadOnlyList<OrderItem> Items { get; init; } = [];

    /// <summary>要対応・不審請求・一部返金の注意書き。あるものを全部「・」で並べる。どれも無ければ null</summary>
    public string? MoneyNote
    {
        get
        {
            var notes = new List<string>();
            if (Problem is { } p) notes.Add(Domain.Problem.Label(p));
            if (Dispute is { } d) notes.Add($"不審請求 ({Domain.Dispute.Label(d)})");
            if (RefundedAmount > 0 && Status != Domain.Status.Refunded) notes.Add($"一部返金 {Catalog.Yen(RefundedAmount)}");
            return notes.Count == 0 ? null : string.Join("・", notes);
        }
    }

    /// <summary>会場で渡すもの (物販・チケット) が入っているか</summary>
    public bool NeedsHanding => Items.Any(i => i.Kind != Domain.Kind.Download);

    /// <summary>中身がチケットだけなら「入場」、それ以外は「受け取り」</summary>
    public string HandWord => Items.Count > 0 && Items.All(i => i.Kind == Domain.Kind.Ticket) ? "入場" : "受け取り";
}

public static partial class OrderCode
{
    /// <summary>受け取り・入場の番号の形。紛らわしい文字 (0O1Il) を除いた 12 文字</summary>
    [GeneratedRegex("^[A-HJ-NP-Za-km-z2-9]{12}$")]
    public static partial Regex Pattern();

    /// <summary>スタッフの注文の画面の URL の頭 (/staff/o/&lt;code&gt;)。scan.ts にも data-* で渡す</summary>
    public const string StaffPrefix = "/staff/o/";

    [GeneratedRegex("^" + StaffPrefix + "([A-Za-z0-9]+)$")]
    private static partial Regex StaffPath();

    public static bool IsCode(string? s) => s is not null && Pattern().IsMatch(s);

    /// <summary>QR を読んだ文字列から注文の番号を取り出す。URL (/staff/o/&lt;code&gt;) でも番号だけでもよい</summary>
    public static string? FromScan(string text)
    {
        var t = text.Trim();
        if (IsCode(t)) return t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var url)) return null;
        var m = StaffPath().Match(url.AbsolutePath);
        return m.Success && IsCode(m.Groups[1].Value) ? m.Groups[1].Value : null;
    }
}

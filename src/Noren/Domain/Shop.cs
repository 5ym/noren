namespace Noren.Domain;

public sealed record ShopLink(string Label, string Href);

/// <summary>
/// 店の情報。管理画面の「お店の設定」(/admin/settings) で書き換え、DB の setting に持つ。
/// ここにあるのは形と、まだ何も設定していないときの見本の値だけ (個人の情報は入れない)。
/// </summary>
public sealed record Shop
{
    /// <summary>店の名前。ページのタイトルとメールの件名に出る</summary>
    public required string Name { get; init; }
    /// <summary>トップの見出しの下に出す一言</summary>
    public required string Tagline { get; init; }
    /// <summary>問い合わせ先。特定商取引法の表記・メールの末尾にも出る。空なら出さない</summary>
    public required string Email { get; init; }
    /// <summary>運営者の名前。空なら出さない</summary>
    public required string Owner { get; init; }
    /// <summary>運営者のサイトや SNS。足元とお店についてに並べる</summary>
    public required IReadOnlyList<ShopLink> Links { get; init; }
    /// <summary>「お店について」の本文 (保存時に sanitize 済みの HTML)</summary>
    public required string AboutHtml { get; init; }
    /// <summary>特定商取引法に基づく表記。行の見出しは <see cref="ShopDefaults.TokushohoRows"/></summary>
    public required IReadOnlyDictionary<string, string> Tokushoho { get; init; }
}

public static class ShopDefaults
{
    public static readonly (string Key, string Label)[] TokushohoRows =
    [
        ("seller", "販売業者"),
        ("manager", "運営責任者"),
        ("address", "所在地"),
        ("phone", "電話番号"),
        ("price", "販売価格"),
        ("fees", "商品代金以外の必要料金"),
        ("payment", "支払方法"),
        ("timing", "支払時期"),
        ("delivery", "商品の引渡時期"),
        ("returns", "返品・キャンセル"),
        ("environment", "動作環境"),
    ];

    /// <summary>
    /// メールに書くダウンロード用リンクの有効期間 (日)。ファイルは添付でも送るので、
    /// これは添付が開けなかった人の保険。転送されたリンクがいつまでも生きないよう切る。
    /// </summary>
    public const int DownloadDays = 30;

    public static readonly Shop Value = new()
    {
        Name = "noren",
        Tagline = "ダウンロード商品はお支払いのあとすぐメールで。グッズとチケットは、メールの QR を会場で見せるだけ。",
        Email = "",
        Owner = "",
        Links = [],
        AboutHtml =
            "<p>このページは管理画面の「お店の設定」で書き換えられます。お店の紹介、扱っている商品、問い合わせ先などを書いてください。</p>" +
            "<h2>ご購入からお届けまで</h2>" +
            "<p>お支払いは Stripe の決済ページで行います。カード番号は Stripe が扱い、当店には届きません。</p>" +
            "<ul><li>ダウンロード商品: お支払いが済むと、ファイルを添付したメールとダウンロード用のリンクをお送りします</li>" +
            "<li>会場で受け取る商品・入場チケット: 注文ページのリンクをメールでお送りします。ページに出る QR コードを会場でスタッフに見せてください</li></ul>" +
            "<p>コンビニ払い・銀行振込を選んだ場合は、入金の確認が取れた時点でお送りします。</p>",
        Tokushoho = new Dictionary<string, string>
        {
            ["seller"] = "(管理画面で設定してください)",
            ["manager"] = "(管理画面で設定してください)",
            ["address"] = "請求があった場合、遅滞なく開示します。下記の連絡先までご請求ください。",
            ["phone"] = "請求があった場合、遅滞なく開示します。下記の連絡先までご請求ください。",
            ["price"] = "各商品ページに表示した金額(消費税込)",
            ["fees"] = "なし(銀行振込の振込手数料はお客様のご負担です)",
            ["payment"] = "クレジットカードほか、決済ページ(Stripe)に表示される方法。当日払いの予約は会場で現金",
            ["timing"] = "ご注文時にお支払いが確定します。コンビニ払い・銀行振込は決済ページに表示される期限内に、当日払いの予約は受け取りのときにお支払いください",
            ["delivery"] = "ダウンロード商品はお支払い完了後すぐメールでお送りします。会場で受け取る商品とチケットは、開催日に会場でお渡しします",
            ["returns"] = "商品の性質上、欠陥がある場合を除き返品・返金には応じません。チケットはお客様の都合による払い戻しはできません",
            ["environment"] = "ダウンロード商品は商品ページに記載した環境でご利用ください(Windows 専用のものは商品ページに記載しています)",
        },
    };
}

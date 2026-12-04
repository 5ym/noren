using System.Globalization;
using System.Text.RegularExpressions;

namespace Noren.Domain;

/// <summary>
/// 商品の種類。
///   download … 決済のあとファイルをメールで送る (ダウンロード販売)
///   goods    … 会場で受け取る物販。サイズなどの種類 (variant) を持てる
///   ticket   … 入場チケット。受付で QR を見せて入る。種類 (大人・子ども など) を持てる
/// DB には文字列のまま入っている。
/// </summary>
public static class Kind
{
    public const string Download = "download";
    public const string Goods = "goods";
    public const string Ticket = "ticket";

    public static readonly string[] All = [Download, Goods, Ticket];

    public static bool IsKind(string? v) => v is Download or Goods or Ticket;

    public static string Label(string kind) => kind switch
    {
        Goods => "会場で受け取り",
        Ticket => "入場チケット",
        _ => "ダウンロード商品",
    };

    /// <summary>管理画面で種類を選ぶときの説明</summary>
    public static string Help(string kind) => kind switch
    {
        Goods => "会場で受け取る。サイズなどの種類を付けられる",
        Ticket => "受付で QR を見せて入場。大人・子どもなどの種類を付けられる",
        _ => "決済のあとファイルをメールで送る",
    };
}

/// <summary>商品の種類 (サイズ・色・大人/子ども など)。価格は商品単位。</summary>
public sealed record Variant
{
    public long Id { get; init; }
    public string Name { get; init; } = "";
    public long SortOrder { get; init; }
}

/// <summary>商品。DB の product の 1 行。</summary>
public sealed record Product
{
    /// <summary>URL とフォルダ名。作ったあとは変えられない</summary>
    public required string Slug { get; init; }
    /// <summary>作ったあとは変えられない (送るファイルや受け取りの扱いが変わるため)</summary>
    public required string Kind { get; init; }
    public required string Name { get; init; }
    /// <summary>税込・円。0 なら決済を通さずに申し込みだけ受ける</summary>
    public long Price { get; init; }
    /// <summary>通常価格。Price より高いときだけ取り消し線で出す</summary>
    public long? ListPrice { get; init; }
    public string Description { get; init; } = "";
    /// <summary>exe 形式など、Windows パソコンでしか使えない商品 (download だけ)</summary>
    public bool WindowsOnly { get; init; }
    /// <summary>当日、会場で現金で払う予約を受け付ける (goods / ticket だけ)</summary>
    public bool PayOnSite { get; init; }
    /// <summary>false なら一覧に出さず、URL 直打ちでも 404</summary>
    public bool Active { get; init; }
    public long SortOrder { get; init; }
    public long CreatedAt { get; init; }
    public long UpdatedAt { get; init; }
}

/// <summary>一覧や商品ページに出す形。ファイルや画像の有無を添える。</summary>
public sealed record ProductView
{
    public required Product Product { get; init; }
    public required IReadOnlyList<Variant> Variants { get; init; }
    public required IReadOnlyList<string> Files { get; init; }
    /// <summary>画像のファイル名 (表示順)。1 枚目が代表</summary>
    public required IReadOnlyList<string> Images { get; init; }
    /// <summary>sanitize 済みの HTML (平文の説明は段落に変換)</summary>
    public required string DescriptionHtml { get; init; }
    /// <summary>meta やカードの 1 行目など、タグ無しで欲しいとき</summary>
    public required string DescriptionText { get; init; }

    public string Slug => Product.Slug;
    public string Kind => Product.Kind;
    public string Name => Product.Name;
    public long Price => Product.Price;
    public bool Active => Product.Active;

    /// <summary>買える状態か。download はファイルが 1 つ以上あって公開、ほかは公開</summary>
    public bool Available => Product.Active && (Product.Kind != Domain.Kind.Download || Files.Count > 0);

    /// <summary>通常価格が高いときの割引率 (%)。無ければ 0</summary>
    public int Off => Catalog.OffPercent(Product.Price, Product.ListPrice);

    public string? ImageUrl => Images.Count > 0 ? Catalog.ImageUrlOf(Product, Images[0]) : null;

    /// <summary>説明の 1 段落目 (カードに出す)</summary>
    public string Lead => DescriptionText.Split('\n').FirstOrDefault(l => l.Trim() != "") ?? "";
}

public static partial class Catalog
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    public static partial Regex Slug();

    /// <summary>1 つの商品 (種類) で選べる数量の上限</summary>
    public const int MaxCount = 99;

    /// <summary>画像 1 枚の URL。updatedAt を付けているので長くキャッシュしてよい</summary>
    public static string ImageUrlOf(Product p, string name) =>
        $"/products/{p.Slug}/images/{Uri.EscapeDataString(name)}?v={p.UpdatedAt}";

    /// <summary>数量の入力欄の name。種類の無い商品は qty、種類ごとは qty-&lt;id&gt;</summary>
    public static string QtyField(long? variantId) => variantId is null ? "qty" : $"qty-{variantId}";

    /// <summary>当日販売の数量の欄の name。q:&lt;slug&gt; か q:&lt;slug&gt;:&lt;種類の id&gt;</summary>
    public static string CounterField(string slug, long? variantId) =>
        variantId is null ? $"q:{slug}" : $"q:{slug}:{variantId}";

    /// <summary>円の表示。Stripe の JPY は最小単位が円なので、金額はこのまま Stripe に渡る。</summary>
    public static string Yen(long amount) => "¥" + amount.ToString("#,0", CultureInfo.InvariantCulture);

    public static int OffPercent(long price, long? listPrice) =>
        listPrice is { } l && l > price ? (int)Math.Round((1 - (double)price / l) * 100) : 0;
}

using System.Globalization;
using System.Text.RegularExpressions;
using Noren.Data;

namespace Noren.Domain;

/// <summary>画面に返す、人が読む失敗。</summary>
public sealed class SelectionException(string message) : Exception(message);

/// <summary>フォームの数量と連絡先を読む。form は欄の name から値を返す (無ければ null)。</summary>
public static partial class Selection
{
    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]+$")]
    private static partial Regex Email();

    static long Count(string? raw, long fallback)
    {
        if (raw is null || raw.Trim() == "") return fallback;
        if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 0 || n > Catalog.MaxCount)
            throw new SelectionException($"数量は 0〜{Catalog.MaxCount} で入れてください");
        return n;
    }

    static Orders.NewItem Line(ProductView p, Variant? v, long n) =>
        new(p.Slug, p.Name, p.Kind, v?.Id, v?.Name, p.Price, n);

    /// <summary>
    /// 商品ページのフォームの数量を明細にする。価格は商品の今の値段。
    /// ダウンロード商品は 1 点だけ。種類の無い商品は qty (無ければ 1)、種類のある商品は
    /// qty-&lt;種類の id&gt; を全部読む。合わせて 1 つも無ければ断る。
    /// </summary>
    public static List<Orders.NewItem> FromProductForm(Func<string, string?> form, ProductView p)
    {
        if (p.Kind == Kind.Download) return [Line(p, null, 1)];
        var items = p.Variants.Count == 0
            ? [Line(p, null, Count(form(Catalog.QtyField(null)), 1))]
            : p.Variants.Select(v => Line(p, v, Count(form(Catalog.QtyField(v.Id)), 0))).ToList();
        var picked = items.Where(i => i.Count > 0).ToList();
        if (picked.Count == 0) throw new SelectionException("数量を選んでください");
        return picked;
    }

    /// <summary>
    /// 当日販売の画面 (複数の商品をまとめて売る) の数量を明細にする。
    /// 会場で売るのは物販とチケットだけ (ダウンロード商品は送り先が要るので Checkout から)。
    /// </summary>
    public static List<Orders.NewItem> FromCounterForm(Func<string, string?> form, IEnumerable<ProductView> products)
    {
        var items = new List<Orders.NewItem>();
        foreach (var p in products)
        {
            if (p.Kind == Kind.Download || !p.Active) continue;
            if (p.Variants.Count == 0)
            {
                var n = Count(form(Catalog.CounterField(p.Slug, null)), 0);
                if (n > 0) items.Add(Line(p, null, n));
            }
            else
            {
                foreach (var v in p.Variants)
                {
                    var n = Count(form(Catalog.CounterField(p.Slug, v.Id)), 0);
                    if (n > 0) items.Add(Line(p, v, n));
                }
            }
        }
        if (items.Count == 0) throw new SelectionException("商品を 1 つ以上選んでください");
        return items;
    }

    /// <summary>予約・申し込みのフォームの連絡先。メールは必須、名前は受付で呼ぶので必須</summary>
    public static (string Email, string Name) Contact(Func<string, string?> form)
    {
        var email = (form("email") ?? "").Trim();
        if (!Email().IsMatch(email) || email.Length > 200) throw new SelectionException("メールアドレスを入れてください");
        return (email, Name(form));
    }

    /// <summary>予約・申し込みのフォームの名前 (受付で呼ぶので必須)</summary>
    public static string Name(Func<string, string?> form)
    {
        var name = (form("name") ?? "").Trim();
        if (name == "" || name.Length > 100) throw new SelectionException("お名前を 100 文字以内で入れてください");
        return name;
    }
}

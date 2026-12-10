using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc.Razor;
using Noren.Domain;

namespace Noren.Slices;

/// <summary>
/// 画面の小さな部品 (アイコン・ロゴ・通知)。どの画面も <c>@Icon("mail")</c> のように呼ぶ (_ViewImports の using static)
/// </summary>
public static class Ui
{
    /// <summary>線のアイコン (lucide のパス)。ライブラリを入れるほど数が無いので、使うものだけここに持つ。文字と同じ色で出る</summary>
    public static readonly Dictionary<string, string> Paths = new()
    {
        ["zap"] = "M13 2 3 14h9l-1 8 10-12h-9l1-8z",
        ["shield"] = "M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1.17 1.17 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1zM9 12l2 2 4-4",
        ["mail"] = "M4 4h16a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2zM22 7l-8.97 5.7a1.94 1.94 0 0 1-2.06 0L2 7",
        ["download"] = "M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4M7 10l5 5 5-5M12 15V3",
        ["check"] = "M20 6 9 17l-5-5",
        ["file"] = "M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8zM14 3v5h5",
        ["zoom-in"] = "M11 19a8 8 0 1 0 0-16 8 8 0 0 0 0 16zM21 21l-4.3-4.3M11 8v6M8 11h6",
        ["chevron-left"] = "m15 18-6-6 6-6",
        ["chevron-right"] = "m9 18 6-6-6-6",
        ["x"] = "M18 6 6 18M6 6l12 12",
        ["credit-card"] = "M2 5h20a0 0 0 0 1 0 0v14H2zM2 10h20",
        ["monitor"] = "M4 3h16a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2zM8 21h8M12 17v4",
        ["home"] = "m3 9 9-7 9 7v11a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2zM9 22V12h6v10",
        ["ticket"] = "M2 9a3 3 0 0 1 0 6v2a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-2a3 3 0 0 1 0-6V7a2 2 0 0 0-2-2H4a2 2 0 0 0-2 2zM13 5v2M13 17v2M13 11v2",
        ["package"] = "M11 21.73a2 2 0 0 0 2 0l7-4A2 2 0 0 0 21 16V8a2 2 0 0 0-1-1.73l-7-4a2 2 0 0 0-2 0l-7 4A2 2 0 0 0 3 8v8a2 2 0 0 0 1 1.73zM12 22V12M3.3 7 12 12l8.7-5M7.5 4.27l9 5.15",
        ["scan"] = "M3 7V5a2 2 0 0 1 2-2h2M17 3h2a2 2 0 0 1 2 2v2M21 17v2a2 2 0 0 1-2 2h-2M7 21H5a2 2 0 0 1-2-2v-2M7 12h10",
        ["list"] = "M3 6h.01M3 12h.01M3 18h.01M8 6h13M8 12h13M8 18h13",
        ["banknote"] = "M2 6h20v12H2zM12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6zM6 12h.01M18 12h.01",
        ["globe"] = "M12 22a10 10 0 1 0 0-20 10 10 0 0 0 0 20zM2 12h20M12 2a15.3 15.3 0 0 1 4 10 15.3 15.3 0 0 1-4 10 15.3 15.3 0 0 1-4-10 15.3 15.3 0 0 1 4-10z",
        ["store"] = "M6 2 3 6v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2V6l-3-4zM3 6h18M16 10a4 4 0 0 1-8 0",
        ["upload"] = "M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4M17 8l-5-5-5 5M12 3v12",
        ["users"] = "M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2M9 11a4 4 0 1 0 0-8 4 4 0 0 0 0 8zM22 21v-2a4 4 0 0 0-3-3.87M16 3.13a4 4 0 0 1 0 7.75",
        ["settings"] = "M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6zM19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 1 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06A1.65 1.65 0 0 0 4.68 15a1.65 1.65 0 0 0-1.51-1H3a2 2 0 1 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06A1.65 1.65 0 0 0 9 4.68a1.65 1.65 0 0 0 1-1.51V3a2 2 0 1 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06A1.65 1.65 0 0 0 19.4 9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 1 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z",
    };

    static readonly HtmlEncoder Attr = HtmlEncoder.Default;

    /// <summary>線のアイコン。名前・大きさ・クラスはコードの中の決まった値だけ (利用者の入力は渡さない)</summary>
    public static HtmlString Icon(string name, string size = "1.25rem", string cls = "") =>
        new($"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" class="icon {Attr.Encode(cls)}" style="width: {Attr.Encode(size)}; height: {Attr.Encode(size)}" aria-hidden="true"><path d="{Attr.Encode(Paths[name])}"></path></svg>""");

    /// <summary>favicon と同じ暖簾。色は文字の色に合わせる</summary>
    public static readonly HtmlString Logo = new("""<svg class="logo-mark" viewBox="0 0 32 32" aria-hidden="true"><rect width="32" height="32" rx="7" fill="currentColor"></rect><rect class="cut" x="5" y="7" width="22" height="2.5" rx="1.25"></rect><rect class="cut" x="6" y="10.5" width="5.5" height="15" rx="1"></rect><rect class="cut" x="13.25" y="10.5" width="5.5" height="15" rx="1"></rect><rect class="cut" x="20.5" y="10.5" width="5.5" height="15" rx="1"></rect></svg>""");

    /// <summary>商品の種類のアイコン (画像の無い商品)</summary>
    public static string KindIcon(ProductView p) => p.Kind switch
    {
        Kind.Ticket => "ticket",
        Kind.Goods => "package",
        _ => p.Product.WindowsOnly ? "monitor" : "file",
    };

    /// <summary>管理画面の商品の状態のバッジ</summary>
    public static HtmlString ProductState(ProductView p) => new(
        !p.Active ? """<span class="badge">非公開</span>"""
        : p.Available ? """<span class="badge ok">販売中</span>"""
        : """<span class="badge warn">準備中 (ファイル無し)</span>""");

    /// <summary>
    /// 通知。印と言葉を添え、色だけに頼らない。err は role=alert、ほかは role=status。印は CSS で描き、読み上げと本文の文字に混ぜない。
    /// tone は ok・warn・err・info
    /// </summary>
    public static IHtmlContent Notice(string tone, string text, string? cls = null) => new NoticeContent(tone, cls, text, null);

    /// <summary>中身に印の付いた HTML を入れる通知 (<c>@Notice("warn", @&lt;text&gt;…&lt;/text&gt;)</c>)</summary>
    public static IHtmlContent Notice(string tone, Func<object?, HelperResult> body, string? cls = null) => new NoticeContent(tone, cls, null, body(null));

    sealed class NoticeContent(string tone, string? cls, string? text, IHtmlContent? html) : IHtmlContent
    {
        public void WriteTo(TextWriter writer, HtmlEncoder encoder)
        {
            var mark = tone switch
            {
                "ok" => "✓",
                "warn" => "⚠",
                "err" => "✕",
                _ => "ⓘ",
            };
            writer.Write("<div class=\"notice ");
            encoder.Encode(writer, tone);
            writer.Write(' ');
            encoder.Encode(writer, cls ?? "");
            writer.Write("\" role=\"");
            writer.Write(tone == "err" ? "alert" : "status");
            writer.Write("\"><span class=\"notice-icon\" aria-hidden=\"true\" data-mark=\"");
            writer.Write(mark);
            writer.Write("\"></span><span>");
            if (text is not null) encoder.Encode(writer, text);
            html?.WriteTo(writer, encoder);
            writer.Write("</span></div>");
        }
    }
}

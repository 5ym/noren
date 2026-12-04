using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Noren.Domain;

/// <summary>
/// 商品説明と「お店について」のリッチテキスト。管理画面のエディタが HTML を出し、DB にはその HTML を
/// そのまま持つ。表示するときは必ず Sanitize を通す (書くのは admin ロールだけだが、
/// DB に何が入っていても画面に script が出ない状態を保つ)。
///
/// 許可するタグと属性を列挙して、それ以外は捨てる。エディタが出すものだけ通せばよく、
/// 汎用の HTML sanitizer は要らない。
///
/// 正規表現の置換を重ねると、消した跡から新しいタグができたり (`&lt;scr&lt;script&gt;ipt&gt;`)、
/// エスケープを 2 回戻したりする。なので入力は先頭から 1 回だけ読んでタグと文字に分け (tokenize)、
/// それを組み立て直す。文字は実体参照を 1 回だけ戻してから、出すときに 1 回だけエスケープする。
/// </summary>
public static partial class RichText
{
    static readonly HashSet<string> Allowed =
        ["p", "br", "strong", "em", "u", "s", "h2", "h3", "ul", "ol", "li", "a", "blockquote", "code", "pre", "hr"];

    /// <summary>閉じタグを持たないもの。</summary>
    static readonly HashSet<string> Void = ["br", "hr"];

    /// <summary>中身ごと捨てるもの。</summary>
    static readonly HashSet<string> RawText = ["script", "style"];

    /// <summary>HtmlToText で、閉じたところを改行にするもの。</summary>
    static readonly HashSet<string> Block = ["p", "li", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre", "div"];

    /// <summary>古い書き方を寄せる (ブラウザの編集コマンドは b・i・strike を出す)。</summary>
    static readonly Dictionary<string, string> Alias = new() { ["b"] = "strong", ["i"] = "em", ["strike"] = "s" };

    [GeneratedRegex("^(https?://|mailto:)", RegexOptions.IgnoreCase)]
    private static partial Regex SafeHref();

    [GeneratedRegex(@"&(?:#(\d{1,7})|#[xX]([0-9a-fA-F]{1,6})|([a-zA-Z]+));")]
    private static partial Regex Entity();

    [GeneratedRegex(@"^\s*<[a-z]", RegexOptions.IgnoreCase)]
    private static partial Regex LooksHtml();

    [GeneratedRegex(@"\n{2,}")]
    private static partial Regex ParagraphBreak();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>文字にも属性値 (引用符の中) にもそのまま置ける形にする。</summary>
    public static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            sb.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&#39;",
                _ => c.ToString(),
            });
        }
        return sb.ToString();
    }

    /// <summary>
    /// 実体参照を戻す。1 回の置換でやるので &amp;amp;lt; は &amp;lt; という文字になり、
    /// &lt; までは戻らない。知らない名前はそのまま残す。
    /// </summary>
    static string DecodeEntities(string s) => Entity().Replace(s, m =>
    {
        if (m.Groups[3].Success)
        {
            return m.Groups[3].Value switch
            {
                "amp" => "&",
                "lt" => "<",
                "gt" => ">",
                "quot" => "\"",
                "apos" => "'",
                "nbsp" => " ",
                _ => m.Value,
            };
        }
        var code = m.Groups[1].Success
            ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)
            : long.Parse(m.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var valid = code > 0 && code <= 0x10ffff && !(code >= 0xd800 && code <= 0xdfff);
        return valid ? char.ConvertFromUtf32((int)code) : "�";
    });

    abstract record Token;
    /// <summary>タグ。名前は小文字、属性値は実体参照を戻してある。</summary>
    sealed record Tag(string Name, bool Closing, Dictionary<string, string> Attrs) : Token;
    /// <summary>文字。実体参照は戻してある。</summary>
    sealed record Text(string Value) : Token;

    static bool IsSpace(char c) => char.IsWhiteSpace(c);
    static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    static bool IsAsciiAlnum(char c) => IsAsciiLetter(c) || c is >= '0' and <= '9';

    /// <summary>
    /// &lt; の位置からタグを 1 つ読む。タグ名が続かなければ null (その &lt; は文字)。
    /// &gt; に届かないまま終わったら eof (ブラウザと同じく、残りは捨てる)。
    /// </summary>
    static (Tag? Tag, int End, bool Eof) ReadTag(string html, int start)
    {
        var j = start + 1;
        var closing = j < html.Length && html[j] == '/';
        if (closing) j++;
        if (j >= html.Length || !IsAsciiLetter(html[j])) return (null, 0, false);
        var nameStart = j;
        while (j < html.Length && IsAsciiAlnum(html[j])) j++;
        var name = html[nameStart..j].ToLowerInvariant();
        var attrs = new Dictionary<string, string>();
        while (j < html.Length)
        {
            var c = html[j];
            if (c == '>') return (new Tag(name, closing, attrs), j + 1, false);
            if (c == '/' || IsSpace(c))
            {
                j++;
                continue;
            }
            var keyStart = j;
            j++;
            while (j < html.Length && !IsSpace(html[j]) && html[j] is not '/' and not '>' and not '=') j++;
            var key = html[keyStart..j];
            while (j < html.Length && IsSpace(html[j])) j++;
            var value = "";
            if (j < html.Length && html[j] == '=')
            {
                j++;
                while (j < html.Length && IsSpace(html[j])) j++;
                var q = j < html.Length ? html[j] : '\0';
                if (q is '"' or '\'')
                {
                    var end = html.IndexOf(q, j + 1);
                    if (end < 0) return (null, 0, true);
                    value = html[(j + 1)..end];
                    j = end + 1;
                }
                else
                {
                    var vs = j;
                    while (j < html.Length && !IsSpace(html[j]) && html[j] != '>') j++;
                    value = html[vs..j];
                }
            }
            var k = key.ToLowerInvariant();
            // 同じ属性が 2 回あれば、ブラウザと同じく最初のものを使う
            attrs.TryAdd(k, DecodeEntities(value));
        }
        return (null, 0, true);
    }

    /// <summary>HTML を先頭から 1 回だけ読んで、タグと文字に分ける。コメントと script / style の中身は捨てる。</summary>
    static List<Token> Tokenize(string html)
    {
        var tokens = new List<Token>();
        var text = new StringBuilder();
        void Flush()
        {
            if (text.Length > 0) tokens.Add(new Text(DecodeEntities(text.ToString())));
            text.Clear();
        }
        var i = 0;
        while (i < html.Length)
        {
            var lt = html.IndexOf('<', i);
            if (lt < 0)
            {
                text.Append(html, i, html.Length - i);
                break;
            }
            text.Append(html, i, lt - i);
            i = lt;
            if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
            {
                var end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                if (end < 0) break;
                i = end + 3;
                continue;
            }
            var (tag, tagEnd, eof) = ReadTag(html, i);
            if (eof) break;
            if (tag is null)
            {
                text.Append('<');
                i++;
                continue;
            }
            Flush();
            i = tagEnd;
            if (!tag.Closing && RawText.Contains(tag.Name))
            {
                // 対応する閉じタグまで読み飛ばす。無ければ残りを全部捨てる
                var close = new Regex($"</{tag.Name}[\\s/>]", RegexOptions.IgnoreCase);
                var found = close.Match(html, i);
                if (!found.Success) break;
                var gt = html.IndexOf('>', found.Index);
                i = gt < 0 ? html.Length : gt + 1;
                continue;
            }
            tokens.Add(tag);
        }
        Flush();
        return tokens;
    }

    static bool IsBlank(string s) => s.Trim().Length == 0;

    /// <summary>エディタは空のときも &lt;p&gt;&lt;/p&gt; を出す。前後の空段落 (と空白) を落とす。</summary>
    static List<string> TrimEmptyParagraphs(List<string> parts)
    {
        var start = 0;
        var end = parts.Count - 1;
        for (; ; )
        {
            while (start <= end && IsBlank(parts[start])) start++;
            if (start > end || parts[start] != "<p>") break;
            var n = start + 1;
            while (n <= end && IsBlank(parts[n])) n++;
            if (n > end || parts[n] != "</p>") break;
            start = n + 1;
        }
        for (; ; )
        {
            while (end >= start && IsBlank(parts[end])) end--;
            if (end < start || parts[end] != "</p>") break;
            var n = end - 1;
            while (n >= start && IsBlank(parts[n])) n--;
            if (n < start || parts[n] != "<p>") break;
            end = n - 1;
        }
        return end < start ? [] : parts.GetRange(start, end - start + 1);
    }

    /// <summary>見た目が HTML か (タグで始まる)。平文の説明との切り分けに使う。</summary>
    public static bool IsHtml(string s) => LooksHtml().IsMatch(s);

    /// <summary>平文の説明を段落に。空行で段落、1 つの改行は &lt;br&gt;。</summary>
    public static string TextToHtml(string text)
    {
        var paragraphs = ParagraphBreak().Split(text.Replace("\r\n", "\n").Trim()).Where(p => p.Trim() != "");
        return string.Concat(paragraphs.Select(p => $"<p>{Escape(p.Trim()).Replace("\n", "<br>")}</p>"));
    }

    /// <summary>
    /// 許可したタグ・属性だけ残す。許可しないタグは中身の文字だけ残す
    /// (script / style は中身ごと捨てる)。何度通しても同じ結果になる。
    /// </summary>
    public static string Sanitize(string html)
    {
        var parts = new List<string>();
        var openLinks = 0;
        foreach (var token in Tokenize(html))
        {
            if (token is Text t)
            {
                parts.Add(Escape(t.Value));
                continue;
            }
            var tag = (Tag)token;
            var name = Alias.GetValueOrDefault(tag.Name, tag.Name);
            if (!Allowed.Contains(name)) continue;
            if (Void.Contains(name))
            {
                if (!tag.Closing) parts.Add($"<{name}>");
                continue;
            }
            if (name == "a")
            {
                if (tag.Closing)
                {
                    // href を落とした <a> の閉じタグは余るので、開いているぶんだけ閉じる
                    if (openLinks > 0)
                    {
                        openLinks--;
                        parts.Add("</a>");
                    }
                    continue;
                }
                var url = tag.Attrs.GetValueOrDefault("href", "").Trim();
                // 危ないリンクは、リンクであることをやめて文字だけ残す
                if (!SafeHref().IsMatch(url)) continue;
                openLinks++;
                parts.Add($"<a href=\"{Escape(url)}\" rel=\"noopener\" target=\"_blank\">");
                continue;
            }
            parts.Add(tag.Closing ? $"</{name}>" : $"<{name}>");
        }
        return string.Concat(TrimEmptyParagraphs(parts)).Trim();
    }

    /// <summary>表示用。HTML ならそのまま (sanitize 済み)、平文なら段落に変換して返す。</summary>
    public static string DescriptionHtml(string description) =>
        IsHtml(description) ? Sanitize(description) : TextToHtml(description);

    /// <summary>meta description やカードの 1 行目など、タグ無しで欲しいとき。</summary>
    public static string HtmlToText(string html)
    {
        var text = new StringBuilder();
        foreach (var token in Tokenize(html))
        {
            switch (token)
            {
                case Text t:
                    text.Append(t.Value);
                    break;
                case Tag { Closing: false } tag when Void.Contains(tag.Name):
                    text.Append('\n');
                    break;
                case Tag { Closing: true } tag when Block.Contains(tag.Name):
                    text.Append('\n');
                    break;
            }
        }
        return string.Join('\n', text.ToString().Split('\n')
            .Select(l => Spaces().Replace(l, " ").Trim())
            .Where(l => l != ""));
    }

    public static string DescriptionText(string description) =>
        IsHtml(description) ? HtmlToText(Sanitize(description)) : description;
}

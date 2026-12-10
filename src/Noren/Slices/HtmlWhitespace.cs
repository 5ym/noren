using System.Text;

namespace Noren.Slices;

/// <summary>
/// 要素の内側の頭と尻の空白だけの文字を落とす (Blazor の Razor コンポーネントの既定 <c>@preservewhitespace false</c> と同じ見た目にする)。
/// <c>&lt;label&gt;\n  &lt;span&gt;</c> の改行と字下げは、インラインの要素の間に空きを作り、ラベルの名前の頭にも付く。
/// 兄弟の要素の間の空白は残す (Blazor も残す)。script と style と textarea の中身には触らない
/// </summary>
public static class HtmlWhitespace
{
    static readonly HashSet<string> Void = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr",
    };

    static readonly string[] Raw = ["script", "style", "textarea"];

    public static string Trim(string html)
    {
        var sb = new StringBuilder(html.Length);
        var i = 0;
        // 直前に書いたのが (中身を持つ要素の) 開始タグか
        var afterStart = false;
        while (i < html.Length)
        {
            if (html[i] != '<')
            {
                var next = html.IndexOf('<', i);
                if (next < 0) next = html.Length;
                var text = html.AsSpan(i, next - i);
                var beforeEnd = next + 1 < html.Length && html[next] == '<' && html[next + 1] == '/';
                if (!(text.IsWhiteSpace() && (afterStart || beforeEnd))) sb.Append(text);
                if (!text.IsWhiteSpace()) afterStart = false;
                i = next;
                continue;
            }
            var close = html.IndexOf('>', i);
            if (close < 0)
            {
                sb.Append(html.AsSpan(i));
                break;
            }
            var tag = html.AsSpan(i, close - i + 1);
            sb.Append(tag);
            i = close + 1;
            if (tag.StartsWith("<!") || tag.StartsWith("</") || tag.EndsWith("/>"))
            {
                afterStart = false;
                continue;
            }
            var name = Name(tag);
            if (Void.Contains(name))
            {
                afterStart = false;
                continue;
            }
            afterStart = true;
            // 中身をそのまま写す要素
            if (Array.Exists(Raw, r => r.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                var end = html.IndexOf($"</{name}", i, StringComparison.OrdinalIgnoreCase);
                if (end < 0) end = html.Length;
                sb.Append(html.AsSpan(i, end - i));
                i = end;
                afterStart = false;
            }
        }
        return sb.ToString();
    }

    static string Name(ReadOnlySpan<char> tag)
    {
        var s = tag[1..];
        var n = 0;
        while (n < s.Length && (char.IsAsciiLetterOrDigit(s[n]) || s[n] == '-')) n++;
        return s[..n].ToString();
    }
}

using System.Diagnostics;
using Noren.Domain;

namespace Noren.Tests;

public class RichTextTests
{
    [Test]
    public async Task 平文は段落になる_空行で段落_1つの改行はbr()
    {
        await Assert.That(RichText.TextToHtml("1 行目\n2 行目\n\n次の段落")).IsEqualTo("<p>1 行目<br>2 行目</p><p>次の段落</p>");
        await Assert.That(RichText.TextToHtml("<b>&</b>")).IsEqualTo("<p>&lt;b&gt;&amp;&lt;/b&gt;</p>");
        await Assert.That(RichText.IsHtml("<p>x</p>")).IsTrue();
        await Assert.That(RichText.IsHtml("ただの文")).IsFalse();
    }

    [Test]
    public async Task エディタが出すタグは通り_それ以外は落ちる()
    {
        const string html =
            "<h2>見出し</h2><p><strong>太字</strong> <em>斜体</em> <u>下線</u> <s>取消</s></p><ul><li>a</li></ul><ol><li>b</li></ol><blockquote><p>引用</p></blockquote><pre><code>x</code></pre><hr>";
        await Assert.That(RichText.Sanitize(html)).IsEqualTo(html);
        await Assert.That(RichText.Sanitize("<p onclick=\"x()\" style=\"color:red\">a</p>")).IsEqualTo("<p>a</p>");
        await Assert.That(RichText.Sanitize("<div><span>a</span></div>")).IsEqualTo("a");
        await Assert.That(RichText.Sanitize("<b>a</b><i>b</i>")).IsEqualTo("<strong>a</strong><em>b</em>");
    }

    [Test]
    public async Task scriptは中身ごと消える()
    {
        await Assert.That(RichText.Sanitize("<p>a</p><script>alert(\"x\")</script><p>b</p>")).IsEqualTo("<p>a</p><p>b</p>");
        await Assert.That(RichText.Sanitize("<style>p{}</style><p>a</p>")).IsEqualTo("<p>a</p>");
        await Assert.That(RichText.Sanitize("<!-- c --><p>a</p>")).IsEqualTo("<p>a</p>");
    }

    [Test]
    public async Task リンクはhttpとmailtoだけ_危ないものは文字だけ残る()
    {
        await Assert.That(RichText.Sanitize("<a href=\"https://example.com\" onclick=\"x\">x</a>"))
            .IsEqualTo("<a href=\"https://example.com\" rel=\"noopener\" target=\"_blank\">x</a>");
        await Assert.That(RichText.Sanitize("<a href=\"mailto:a@b.c\">m</a>"))
            .IsEqualTo("<a href=\"mailto:a@b.c\" rel=\"noopener\" target=\"_blank\">m</a>");
        await Assert.That(RichText.Sanitize("<a href=\"javascript:alert(1)\">x</a>")).IsEqualTo("x");
        await Assert.That(RichText.Sanitize("<a>x</a>")).IsEqualTo("x");
    }

    [Test]
    public async Task 消した跡からタグが組み上がらない()
    {
        await Assert.That(RichText.Sanitize("<scr<script>ipt>alert(1)</script>")).IsEqualTo("ipt&gt;alert(1)");
        await Assert.That(RichText.Sanitize("<<script>script>alert(1)<</script>/script>")).IsEqualTo("&lt;/script&gt;");
        await Assert.That(RichText.Sanitize("<!--<!-- x -->--><p>a</p>")).IsEqualTo("--&gt;<p>a</p>");
        // 閉じていないコメントやタグは、ブラウザと同じく残りを捨てる
        await Assert.That(RichText.Sanitize("<p>a</p><!-- <script>alert(1)</script>")).IsEqualTo("<p>a</p>");
        await Assert.That(RichText.Sanitize("<p>a</p><a href=\"https://e.com/ x")).IsEqualTo("<p>a</p>");
        await Assert.That(RichText.Sanitize("<p>a</p><script>alert(1)")).IsEqualTo("<p>a</p>");
        await Assert.That(RichText.Sanitize("<SCRIPT >alert(1)</SCRIPT ><p>a</p>")).IsEqualTo("<p>a</p>");
    }

    [Test]
    public async Task 文の中の記号はエスケープし_実体参照は1回だけ戻す()
    {
        await Assert.That(RichText.Sanitize("<p>1 < 2 & 3 > 0</p>")).IsEqualTo("<p>1 &lt; 2 &amp; 3 &gt; 0</p>");
        await Assert.That(RichText.Sanitize("<p>&lt;script&gt;</p>")).IsEqualTo("<p>&lt;script&gt;</p>");
        // &amp;lt; は「&lt;」という文字。< にはならない
        await Assert.That(RichText.Sanitize("<p>&amp;lt;script&amp;gt;</p>")).IsEqualTo("<p>&amp;lt;script&amp;gt;</p>");
        await Assert.That(RichText.HtmlToText("<p>&amp;lt;script&amp;gt;</p>")).IsEqualTo("&lt;script&gt;");
        await Assert.That(RichText.HtmlToText("<p>&#60;b&#x3e; &quot;q&quot; &#39;s&#39;</p>")).IsEqualTo("<b> \"q\" 's'");
    }

    [Test]
    public async Task hrefの引用符で属性を抜け出せない()
    {
        await Assert.That(RichText.Sanitize("<a href='https://e.com/\"onmouseover=\"alert(1)'>x</a>"))
            .IsEqualTo("<a href=\"https://e.com/&quot;onmouseover=&quot;alert(1)\" rel=\"noopener\" target=\"_blank\">x</a>");
        await Assert.That(RichText.Sanitize("<a href=\"https://e.com/\"><b>x</b></a>"))
            .IsEqualTo("<a href=\"https://e.com/\" rel=\"noopener\" target=\"_blank\"><strong>x</strong></a>");
        await Assert.That(RichText.Sanitize("<a href=https://e.com/'x>y</a>"))
            .IsEqualTo("<a href=\"https://e.com/&#39;x\" rel=\"noopener\" target=\"_blank\">y</a>");
        // 属性値の &amp; は & として読み、出すときに 1 回だけエスケープする
        await Assert.That(RichText.Sanitize("<a href=\"https://e.com/?a=1&amp;b=2\">x</a>"))
            .IsEqualTo("<a href=\"https://e.com/?a=1&amp;b=2\" rel=\"noopener\" target=\"_blank\">x</a>");
    }

    [Test]
    public async Task 実体参照で書いたjavascriptも通らない()
    {
        await Assert.That(RichText.Sanitize("<a href=\"&#106;avascript:alert(1)\">x</a>")).IsEqualTo("x");
        await Assert.That(RichText.Sanitize("<a href=\"java&#x09;script:alert(1)\">x</a>")).IsEqualTo("x");
        await Assert.That(RichText.Sanitize("<a href=\"javascript:x\" href=\"https://e.com/\">x</a>")).IsEqualTo("x");
    }

    [Test]
    [Arguments("<p>&amp;lt; &lt; &gt; &quot; ' \"</p>")]
    [Arguments("<a href='https://e.com/?q=\"&amp;'>x</a>")]
    [Arguments("<scr<script>ipt>alert(1)</script>")]
    [Arguments("<p></p><p>a&nbsp;b</p><p></p>")]
    public async Task 何度通しても同じ(string html)
    {
        var once = RichText.Sanitize(html);
        await Assert.That(RichText.Sanitize(once)).IsEqualTo(once);
    }

    [Test]
    public async Task 空の段落の繰り返しが長くても時間がかからない()
    {
        var html = "<p></p>" + string.Concat(Enumerable.Repeat(" <p></p>", 50_000)) + "x";
        var sw = Stopwatch.StartNew();
        await Assert.That(RichText.Sanitize(html)).IsEqualTo("x");
        await Assert.That(sw.ElapsedMilliseconds).IsLessThan(1000);
    }

    [Test]
    public async Task 空の段落は無いものとする()
    {
        await Assert.That(RichText.Sanitize("<p></p>")).IsEqualTo("");
        await Assert.That(RichText.Sanitize("<p></p><p>a</p><p></p>")).IsEqualTo("<p>a</p>");
    }

    [Test]
    public async Task タグ無しの文にできる()
    {
        await Assert.That(RichText.HtmlToText("<h2>題</h2><p>a<br>b</p><ul><li>c</li></ul>")).IsEqualTo("題\na\nb\nc");
        await Assert.That(RichText.HtmlToText("<p>&amp; &lt;x&gt;</p>")).IsEqualTo("& <x>");
    }

    [Test]
    public async Task 説明の2つの表し方が同じ入口で使える()
    {
        await Assert.That(RichText.DescriptionHtml("平文\n2 行目")).IsEqualTo("<p>平文<br>2 行目</p>");
        await Assert.That(RichText.DescriptionHtml("<p>html</p>")).IsEqualTo("<p>html</p>");
        await Assert.That(RichText.DescriptionText("平文\n2 行目")).IsEqualTo("平文\n2 行目");
        await Assert.That(RichText.DescriptionText("<h2>a</h2><p>b</p>")).IsEqualTo("a\nb");
    }

    [Test]
    public async Task 古いエディタやブラウザの編集コマンドの出力も寄せる()
    {
        // ブラウザの編集コマンドは div や b を出すことがある
        await Assert.That(RichText.Sanitize("<div>a</div><strike>b</strike>")).IsEqualTo("a<s>b</s>");
    }
}

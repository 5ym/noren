using System.Diagnostics;
using Noren.Domain;

namespace Noren.Tests;

[TestClass]
public class RichTextTests
{
    [TestMethod]
    public void 平文は段落になる_空行で段落_1つの改行はbr()
    {
        Assert.AreEqual("<p>1 行目<br>2 行目</p><p>次の段落</p>", RichText.TextToHtml("1 行目\n2 行目\n\n次の段落"));
        Assert.AreEqual("<p>&lt;b&gt;&amp;&lt;/b&gt;</p>", RichText.TextToHtml("<b>&</b>"));
        Assert.IsTrue(RichText.IsHtml("<p>x</p>"));
        Assert.IsFalse(RichText.IsHtml("ただの文"));
    }

    [TestMethod]
    public void エディタが出すタグは通り_それ以外は落ちる()
    {
        const string html =
            "<h2>見出し</h2><p><strong>太字</strong> <em>斜体</em> <u>下線</u> <s>取消</s></p><ul><li>a</li></ul><ol><li>b</li></ol><blockquote><p>引用</p></blockquote><pre><code>x</code></pre><hr>";
        Assert.AreEqual(html, RichText.Sanitize(html));
        Assert.AreEqual("<p>a</p>", RichText.Sanitize("<p onclick=\"x()\" style=\"color:red\">a</p>"));
        Assert.AreEqual("a", RichText.Sanitize("<div><span>a</span></div>"));
        Assert.AreEqual("<strong>a</strong><em>b</em>", RichText.Sanitize("<b>a</b><i>b</i>"));
    }

    [TestMethod]
    public void scriptは中身ごと消える()
    {
        Assert.AreEqual("<p>a</p><p>b</p>", RichText.Sanitize("<p>a</p><script>alert(\"x\")</script><p>b</p>"));
        Assert.AreEqual("<p>a</p>", RichText.Sanitize("<style>p{}</style><p>a</p>"));
        Assert.AreEqual("<p>a</p>", RichText.Sanitize("<!-- c --><p>a</p>"));
    }

    [TestMethod]
    public void リンクはhttpとmailtoだけ_危ないものは文字だけ残る()
    {
        Assert.AreEqual("<a href=\"https://example.com\" rel=\"noopener\" target=\"_blank\">x</a>", RichText.Sanitize("<a href=\"https://example.com\" onclick=\"x\">x</a>"));
        Assert.AreEqual("<a href=\"mailto:a@b.c\" rel=\"noopener\" target=\"_blank\">m</a>", RichText.Sanitize("<a href=\"mailto:a@b.c\">m</a>"));
        Assert.AreEqual("x", RichText.Sanitize("<a href=\"javascript:alert(1)\">x</a>"));
        Assert.AreEqual("x", RichText.Sanitize("<a>x</a>"));
    }

    [TestMethod]
    public void 消した跡からタグが組み上がらない()
    {
        Assert.AreEqual("ipt&gt;alert(1)", RichText.Sanitize("<scr<script>ipt>alert(1)</script>"));
        Assert.AreEqual("&lt;/script&gt;", RichText.Sanitize("<<script>script>alert(1)<</script>/script>"));
        Assert.AreEqual("--&gt;<p>a</p>", RichText.Sanitize("<!--<!-- x -->--><p>a</p>"));
        // 閉じていないコメントやタグは、ブラウザと同じく残りを捨てる
        Assert.AreEqual("<p>a</p>", RichText.Sanitize("<p>a</p><!-- <script>alert(1)</script>"));
        Assert.AreEqual("<p>a</p>", RichText.Sanitize("<p>a</p><a href=\"https://e.com/ x"));
        Assert.AreEqual("<p>a</p>", RichText.Sanitize("<p>a</p><script>alert(1)"));
        Assert.AreEqual("<p>a</p>", RichText.Sanitize("<SCRIPT >alert(1)</SCRIPT ><p>a</p>"));
    }

    [TestMethod]
    public void 文の中の記号はエスケープし_実体参照は1回だけ戻す()
    {
        Assert.AreEqual("<p>1 &lt; 2 &amp; 3 &gt; 0</p>", RichText.Sanitize("<p>1 < 2 & 3 > 0</p>"));
        Assert.AreEqual("<p>&lt;script&gt;</p>", RichText.Sanitize("<p>&lt;script&gt;</p>"));
        // &amp;lt; は「&lt;」という文字。< にはならない
        Assert.AreEqual("<p>&amp;lt;script&amp;gt;</p>", RichText.Sanitize("<p>&amp;lt;script&amp;gt;</p>"));
        Assert.AreEqual("&lt;script&gt;", RichText.HtmlToText("<p>&amp;lt;script&amp;gt;</p>"));
        Assert.AreEqual("<b> \"q\" 's'", RichText.HtmlToText("<p>&#60;b&#x3e; &quot;q&quot; &#39;s&#39;</p>"));
    }

    [TestMethod]
    public void hrefの引用符で属性を抜け出せない()
    {
        Assert.AreEqual("<a href=\"https://e.com/&quot;onmouseover=&quot;alert(1)\" rel=\"noopener\" target=\"_blank\">x</a>", RichText.Sanitize("<a href='https://e.com/\"onmouseover=\"alert(1)'>x</a>"));
        Assert.AreEqual("<a href=\"https://e.com/\" rel=\"noopener\" target=\"_blank\"><strong>x</strong></a>", RichText.Sanitize("<a href=\"https://e.com/\"><b>x</b></a>"));
        Assert.AreEqual("<a href=\"https://e.com/&#39;x\" rel=\"noopener\" target=\"_blank\">y</a>", RichText.Sanitize("<a href=https://e.com/'x>y</a>"));
        // 属性値の &amp; は & として読み、出すときに 1 回だけエスケープする
        Assert.AreEqual("<a href=\"https://e.com/?a=1&amp;b=2\" rel=\"noopener\" target=\"_blank\">x</a>", RichText.Sanitize("<a href=\"https://e.com/?a=1&amp;b=2\">x</a>"));
    }

    [TestMethod]
    public void 実体参照で書いたjavascriptも通らない()
    {
        Assert.AreEqual("x", RichText.Sanitize("<a href=\"&#106;avascript:alert(1)\">x</a>"));
        Assert.AreEqual("x", RichText.Sanitize("<a href=\"java&#x09;script:alert(1)\">x</a>"));
        Assert.AreEqual("x", RichText.Sanitize("<a href=\"javascript:x\" href=\"https://e.com/\">x</a>"));
    }

    [TestMethod]
    [DataRow("<p>&amp;lt; &lt; &gt; &quot; ' \"</p>")]
    [DataRow("<a href='https://e.com/?q=\"&amp;'>x</a>")]
    [DataRow("<scr<script>ipt>alert(1)</script>")]
    [DataRow("<p></p><p>a&nbsp;b</p><p></p>")]
    public void 何度通しても同じ(string html)
    {
        var once = RichText.Sanitize(html);
        Assert.AreEqual(once, RichText.Sanitize(once));
    }

    [TestMethod]
    public void 空の段落の繰り返しが長くても時間がかからない()
    {
        var html = "<p></p>" + string.Concat(Enumerable.Repeat(" <p></p>", 50_000)) + "x";
        var sw = Stopwatch.StartNew();
        Assert.AreEqual("x", RichText.Sanitize(html));
        Assert.IsLessThan(1000, sw.ElapsedMilliseconds);
    }

    [TestMethod]
    public void 空の段落は無いものとする()
    {
        Assert.AreEqual("", RichText.Sanitize("<p></p>"));
        Assert.AreEqual("<p>a</p>", RichText.Sanitize("<p></p><p>a</p><p></p>"));
    }

    [TestMethod]
    public void タグ無しの文にできる()
    {
        Assert.AreEqual("題\na\nb\nc", RichText.HtmlToText("<h2>題</h2><p>a<br>b</p><ul><li>c</li></ul>"));
        Assert.AreEqual("& <x>", RichText.HtmlToText("<p>&amp; &lt;x&gt;</p>"));
    }

    [TestMethod]
    public void 説明の2つの表し方が同じ入口で使える()
    {
        Assert.AreEqual("<p>平文<br>2 行目</p>", RichText.DescriptionHtml("平文\n2 行目"));
        Assert.AreEqual("<p>html</p>", RichText.DescriptionHtml("<p>html</p>"));
        Assert.AreEqual("平文\n2 行目", RichText.DescriptionText("平文\n2 行目"));
        Assert.AreEqual("a\nb", RichText.DescriptionText("<h2>a</h2><p>b</p>"));
    }

    [TestMethod]
    public void 古いエディタやブラウザの編集コマンドの出力も寄せる()
    {
        // ブラウザの編集コマンドは div や b を出すことがある
        Assert.AreEqual("a<s>b</s>", RichText.Sanitize("<div>a</div><strike>b</strike>"));
    }
}

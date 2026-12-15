using Noren.Slices;

namespace Noren.Tests;

/// <summary>画面の空白のならし方 (前の Blazor の既定と同じ見た目にする)</summary>
[TestClass]
public class HtmlWhitespaceTests
{
    [TestMethod]
    public void 要素の頭と尻の空白だけを落とす()
    {
        Assert.AreEqual("<label><span>名前</span>\n  <input name=\"a\" /></label>", HtmlWhitespace.Trim("<label>\n  <span>名前</span>\n  <input name=\"a\" />\n</label>"));
        // 兄弟の要素の間と、文字のある所の空白は残す
        Assert.AreEqual("<p><a>x</a> <a>y</a> 宛に </p>", HtmlWhitespace.Trim("<p><a>x</a> <a>y</a> 宛に </p>"));
        // 中身の無い要素 (input・img・br と />) の後ろは要素の終わりとして扱う
        Assert.AreEqual("<div><img src=\"a\">\n<br>\n<i>x</i></div>", HtmlWhitespace.Trim("<div><img src=\"a\">\n<br>\n<i>x</i></div>"));
    }

    [TestMethod]
    public void scriptとstyleとtextareaの中身とDOCTYPEの後ろには触らない()
    {
        Assert.AreEqual("<!DOCTYPE html>\n<html><script>\n  a < b;\n</script><textarea>\n x\n</textarea></html>", HtmlWhitespace.Trim("<!DOCTYPE html>\n<html><script>\n  a < b;\n</script><textarea>\n x\n</textarea></html>"));
    }

    [TestMethod]
    public void 人の書いたHTMLはKeepで空白を変えずに戻す()
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        const string user = "<pre><code>a</code>\n</pre><p><b> </b></p>";
        var page = $"<div class=\"prose\">\n  {HtmlWhitespace.Keep(http, user)}\n</div>";
        Assert.AreEqual($"<div class=\"prose\">{user}</div>", HtmlWhitespace.Restore(HtmlWhitespace.Trim(page), http));
        // 印を真似た文字は戻さない (リクエストごとの nonce が合わない)
        Assert.AreEqual("<!--keep:0:0-->", HtmlWhitespace.Restore("<!--keep:0:0-->", http));
    }
}

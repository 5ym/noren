using Noren.Slices;

namespace Noren.Tests;

/// <summary>画面の空白のならし方 (前の Blazor の既定と同じ見た目にする)</summary>
public class HtmlWhitespaceTests
{
    [Test]
    public async Task 要素の頭と尻の空白だけを落とす()
    {
        await Assert.That(HtmlWhitespace.Trim("<label>\n  <span>名前</span>\n  <input name=\"a\" />\n</label>"))
            .IsEqualTo("<label><span>名前</span>\n  <input name=\"a\" /></label>");
        // 兄弟の要素の間と、文字のある所の空白は残す
        await Assert.That(HtmlWhitespace.Trim("<p><a>x</a> <a>y</a> 宛に </p>")).IsEqualTo("<p><a>x</a> <a>y</a> 宛に </p>");
        // 中身の無い要素 (input・img・br と />) の後ろは要素の終わりとして扱う
        await Assert.That(HtmlWhitespace.Trim("<div><img src=\"a\">\n<br>\n<i>x</i></div>")).IsEqualTo("<div><img src=\"a\">\n<br>\n<i>x</i></div>");
    }

    [Test]
    public async Task scriptとstyleとtextareaの中身とDOCTYPEの後ろには触らない()
    {
        await Assert.That(HtmlWhitespace.Trim("<!DOCTYPE html>\n<html><script>\n  a < b;\n</script><textarea>\n x\n</textarea></html>"))
            .IsEqualTo("<!DOCTYPE html>\n<html><script>\n  a < b;\n</script><textarea>\n x\n</textarea></html>");
    }
}

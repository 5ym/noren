using System.Text.RegularExpressions;
using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Noren.E2E;

/// <summary>
/// axe で WCAG 2.2 AA を見る。明るい画面と暗い画面の両方で、公開側・管理・スタッフの画面を回る。
/// </summary>
public abstract class A11yTests : E2ETest
{
    static readonly AxeRunOptions Wcag = new()
    {
        RunOnly = RunOnlyOptions.Tags("wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"),
    };

    async Task Check(string path)
    {
        await Page.GotoAsync(path);
        var result = await Page.RunAxe(Wcag);
        var found = result.Violations.Select(v =>
            $"{v.Id} ({v.Impact}): {v.Help} @ {string.Join(" | ", v.Nodes.Take(5).Select(n => n.Target.ToString()))}").ToList();
        await Assert.That(found).IsEmpty().Because($"{path} の axe の指摘");
    }

    /// <summary>当日払いで予約して、その注文ページ (QR が出る) の道を返す</summary>
    async Task<string> Reserved()
    {
        await Helpers.Reserve(Page, $"a11y-{Guid.NewGuid()}@example.test", "見本 太郎", reserveToggle: new Regex(Regex.Escape("当日払いで予約する(会場で現金)")));
        return new Uri(Page.Url).AbsolutePath;
    }

    [Test]
    [DisplayName("公開側")]
    public async Task PublicPages()
    {
        foreach (var path in new[] { "/", "/items/sample-guide", "/items/sample-tshirt", "/items/sample-ticket", "/about", "/tokushoho" })
            await Check(path);
        // 予約のフォームを開いた状態・注文ページ
        await Page.GotoAsync("/items/sample-tshirt");
        await Page.GetByText("当日払いで予約する(会場で現金)").ClickAsync();
        await Check(await Reserved());
    }

    [Test]
    [DisplayName("管理とスタッフ")]
    public async Task AdminAndStaff()
    {
        var order = await Reserved();
        await Page.GotoAsync(order);
        var code = await Helpers.CodeOn(Page);
        await Helpers.Login(Page);
        foreach (var path in new[]
        {
            "/admin", "/admin/sample-tshirt", "/admin/sample-guide", "/admin/orders", "/admin/settings",
            "/staff", "/staff/sell", "/staff/list?kind=goods", "/staff/list?kind=ticket", "/staff/scan", $"/staff/o/{code}",
        })
            await Check(path);
    }
}

/// <summary>アクセシビリティ (light)</summary>
[NotInParallel(Serial)]
[RetryOnCi]
[InheritsTests]
public class A11yLightTests : A11yTests
{
    protected override ColorScheme Scheme => ColorScheme.Light;
}

/// <summary>アクセシビリティ (dark)</summary>
[NotInParallel(Serial)]
[RetryOnCi]
[InheritsTests]
public class A11yDarkTests : A11yTests
{
    protected override ColorScheme Scheme => ColorScheme.Dark;
}

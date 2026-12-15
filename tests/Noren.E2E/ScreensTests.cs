using Microsoft.Playwright;

namespace Noren.E2E;

/// <summary>
/// 画面の写し。書き換えの前後で見比べるため、画面ごとに広い画面 (明るい・暗い) と
/// スマホの幅 (明るい) で撮り、screens/ に置く。CI は artifact で上げる。
/// 何かを確かめるテストではないので、撮れれば通る。
/// </summary>
[TestClass]
[RetryOnCi]
public class ScreensTests : E2ETest
{
    static readonly (string Tag, int Width, int Height, ColorScheme Scheme)[] Sizes =
    [
        ("wide-light", 1280, 800, ColorScheme.Light),
        ("wide-dark", 1280, 800, ColorScheme.Dark),
        ("phone-light", 390, 844, ColorScheme.Light),
    ];

    async Task Shoot(string name, string path)
    {
        foreach (var s in Sizes)
        {
            // [Timeout] の 3 分を過ぎたら、次の画面に進まず止める
            TestContext.CancellationToken.ThrowIfCancellationRequested();
            await Page.SetViewportSizeAsync(s.Width, s.Height);
            await Page.EmulateMediaAsync(new() { ColorScheme = s.Scheme });
            await Page.GotoAsync(path);
            await Page.ScreenshotAsync(new() { Path = Path.Combine(AppHost.Root, "screens", $"{name}-{s.Tag}.png"), FullPage = true });
        }
    }

    [TestMethod(DisplayName = "画面の写し")]
    [Timeout(180_000)]
    public async Task Screens()
    {
        // 注文ページ (QR が出る) を作る
        await Helpers.Reserve(Page, "screens@example.test", "見本 太郎");
        var order = new Uri(Page.Url).AbsolutePath;
        var code = (await Page.Locator("code").Last.TextContentAsync())?.Trim();

        foreach (var (name, path) in new[]
        {
            ("top", "/"),
            ("item-goods", "/items/sample-tshirt"),
            ("item-download", "/items/sample-guide"),
            ("about", "/about"),
            ("tokushoho", "/tokushoho"),
            ("order", order),
        })
            await Shoot(name, path);

        await Helpers.Login(Page);
        foreach (var (name, path) in new[]
        {
            ("admin", "/admin"),
            ("admin-product", "/admin/sample-tshirt"),
            ("admin-orders", "/admin/orders"),
            ("admin-settings", "/admin/settings"),
            ("staff", "/staff"),
            ("staff-scan", "/staff/scan"),
            ("staff-order", $"/staff/o/{code}"),
            ("staff-list", "/staff/list?kind=ticket"),
            ("staff-sell", "/staff/sell"),
        })
            await Shoot(name, path);
    }
}

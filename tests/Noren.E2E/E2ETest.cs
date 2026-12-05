using Microsoft.Playwright;

namespace Noren.E2E;

/// <summary>
/// e2e のテストの土台。テストごとに新しいブラウザのコンテキスト (Cookie が空) と、それとは別の API の口 (request) を作る。
///
/// テストは 1 つずつ流す (NotInParallel): 商品テーブルもメールの箱も 1 つを共有しているので、並列にするとテスト同士が見合ってしまう。
/// 各クラスに [NotInParallel(E2ETest.Serial)] と [RetryOnCi] を付ける。
/// </summary>
public abstract class E2ETest
{
    public const string Serial = "e2e";

    /// <summary>ブラウザの画面。ログインの Cookie はこのコンテキストに載る</summary>
    protected IPage Page { get; private set; } = null!;

    /// <summary>ブラウザとは Cookie を共有しない API の口 (Webhook を叩くなど)</summary>
    protected IAPIRequestContext Request { get; private set; } = null!;

    IBrowserContext? context;

    /// <summary>明るい・暗いのどちらで開くか (a11y で両方を見る)</summary>
    protected virtual ColorScheme Scheme => ColorScheme.Light;

    /// <summary>本番の前段 (X-Forwarded-Proto を付ける) の代わり。page も request も載る</summary>
    static readonly Dictionary<string, string> Forwarded = new() { ["x-forwarded-proto"] = "http" };

    public static async Task<IBrowserContext> NewContext(ColorScheme scheme = ColorScheme.Light)
    {
        var desktop = new BrowserNewContextOptions(AppHost.Playwright.Devices["Desktop Chrome"]);
        desktop.BaseURL = AppHost.Url;
        desktop.Locale = "ja-JP";
        desktop.ColorScheme = scheme;
        desktop.ExtraHTTPHeaders = Forwarded;
        return await AppHost.Browser.NewContextAsync(desktop);
    }

    [Before(Test)]
    public async Task Open()
    {
        context = await NewContext(Scheme);
        Page = await context.NewPageAsync();
        Request = await AppHost.Playwright.APIRequest.NewContextAsync(new() { BaseURL = AppHost.Url, ExtraHTTPHeaders = Forwarded });
    }

    [After(Test)]
    public async Task Close(TestContext test)
    {
        // 落ちたときは、その時の画面を test-results/ に残す (CI は artifact で上げる)
        if (test.Execution.Result?.State is TestState.Failed && Page is not null)
        {
            var dir = Path.Combine(AppHost.Root, "test-results");
            Directory.CreateDirectory(dir);
            var name = string.Concat(test.Metadata.TestName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            await Page.ScreenshotAsync(new() { Path = Path.Combine(dir, $"{name}.png"), FullPage = true });
        }
        // Open が途中で落ちたときも、元の失敗を隠さないように null を許す
        if (context is not null) await context.CloseAsync();
        if (Request is not null) await Request.DisposeAsync();
    }
}

/// <summary>CI でだけ、落ちたテストを 1 回やり直す (前の Playwright の設定の retries と同じ)。手元では一度で落とす</summary>
public sealed class RetryOnCiAttribute() : RetryAttribute(1)
{
    public override Task<bool> ShouldRetry(TestContext context, Exception exception, int currentRetryCount) =>
        Task.FromResult(Environment.GetEnvironmentVariable("CI") is { Length: > 0 });
}

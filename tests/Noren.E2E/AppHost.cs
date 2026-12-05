using System.Diagnostics;
using System.Reflection;
using Microsoft.Playwright;

namespace Noren.E2E;

/// <summary>
/// テストの前に 1 回だけ、偽の IdP・Stripe・SMTP (Side) を立て、ビルド済みのアプリ (src/Noren) を子のプロセスで起動して、
/// Chromium を上げる。DB とファイルは tests/Noren.E2E/.tmp に毎回作り直す。
///
///   4173  アプリ本体
///   4174  偽 IdP・偽 Stripe・通知の受け口 (Side)
///   4175  偽 SMTP (Side)
///
/// アプリのビルドは、このプロジェクトのビルドが先に済ませる (Noren.E2E.csproj の ProjectReference)。
/// </summary>
public static class AppHost
{
    public const int Port = 4173;
    public static readonly string Url = $"http://127.0.0.1:{Port}";

    /// <summary>リポジトリの直下 (Noren.slnx のあるところ)</summary>
    public static readonly string Root = FindRoot();

    public static IPlaywright Playwright { get; private set; } = null!;
    public static IBrowser Browser { get; private set; } = null!;

    static Process? app;

    static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Noren.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Noren.slnx が見つかりません");
    }

    [Before(HookType.TestSession)]
    public static async Task Start()
    {
        var tmp = Path.Combine(Root, "tests", "Noren.E2E", ".tmp");
        if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        Directory.CreateDirectory(tmp);

        await Side.Start();

        var configuration = typeof(AppHost).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .First(a => a.Key == "Configuration").Value!;
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Root,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { "run", "--project", "src/Noren", "-c", configuration, "--no-build", "--no-launch-profile" })
            start.ArgumentList.Add(arg);
        // アプリは環境変数しか見ない。向き先を全部ローカルの偽物にする
        var env = new Dictionary<string, string>
        {
            ["PORT"] = Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["HOST"] = "127.0.0.1",
            // アプリは Development でなければ PUBLIC_URL が無いと起動しない。本番と同じく入れる
            ["PUBLIC_URL"] = Url,
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            // 1 リクエストごとの情報のログは多すぎるので、警告から上だけ
            ["Logging__LogLevel__Default"] = "Warning",
            ["DB_PATH"] = Path.Combine(tmp, "noren.db"),
            ["PRODUCTS_DIR"] = Path.Combine(tmp, "products"),
            ["STRIPE_SECRET_KEY"] = "sk_test_dummy",
            ["STRIPE_WEBHOOK_SECRET"] = Helpers.WebhookSecret,
            // Checkout の Session を作る・読む先を偽 Stripe に向ける
            ["STRIPE_API_URL"] = Side.Url,
            ["SQUARE_APPLICATION_ID"] = "sq0idp-e2e",
            ["OIDC_ISSUER"] = Side.Issuer,
            ["OIDC_CLIENT_ID"] = Side.ClientId,
            ["OIDC_CLIENT_SECRET"] = Side.ClientSecret,
            ["OIDC_ADMIN_ROLE"] = "admin",
            ["OIDC_STAFF_ROLE"] = "staff",
            ["SMTP_HOST"] = "127.0.0.1",
            ["SMTP_PORT"] = Side.SmtpPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["SMTP_STARTTLS"] = "false",
            ["SMTP_USER"] = "shop",
            ["SMTP_PASSWORD"] = "secret",
            ["MAIL_FROM"] = "shop@example.test",
            ["SHOP_MAIL_TO"] = "shop@example.test",
            ["NOTIFY_WEBHOOK_URL"] = $"{Side.Url}/hooks/notify",
            ["BUYER_LOGIN"] = "email",
            // 買う人の OIDC も同じ偽 IdP に向ける。管理者のロールが載ったトークンでも買う人にしかならないことを確かめる
            ["BUYER_OIDC_ISSUER"] = Side.Issuer,
            ["BUYER_OIDC_CLIENT_ID"] = Side.ClientId,
            ["BUYER_OIDC_CLIENT_SECRET"] = Side.ClientSecret,
            ["BUYER_OIDC_NAME"] = "テスト IdP",
        };
        foreach (var (k, v) in env) start.Environment[k] = v;
        Console.WriteLine($"[e2e] 偽 IdP/SMTP を上げた。.NET のアプリを {Url} で起動する");
        app = Process.Start(start) ?? throw new InvalidOperationException("dotnet run を起動できません");

        await WaitHealthy();

        Playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        Browser = await Playwright.Chromium.LaunchAsync();
    }

    static async Task WaitHealthy()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var until = DateTime.UtcNow.AddSeconds(120);
        while (DateTime.UtcNow < until)
        {
            if (app!.HasExited) throw new InvalidOperationException($"アプリが起動の途中で終わった (exit {app.ExitCode})");
            try
            {
                if ((await http.GetAsync($"{Url}/api/health")).IsSuccessStatusCode) return;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                // まだ起動していない
            }
            await Task.Delay(300);
        }
        throw new TimeoutException($"{Url}/api/health が 120 秒のうちに返らない");
    }

    [After(HookType.TestSession)]
    public static async Task Stop()
    {
        if (Browser is not null) await Browser.CloseAsync();
        Playwright?.Dispose();
        if (app is { HasExited: false })
        {
            app.Kill(entireProcessTree: true);
            await app.WaitForExitAsync();
        }
        await Side.Stop();
    }
}

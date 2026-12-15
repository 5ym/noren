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
///   4176  NOREN_MODE=saas のアプリ (店は *.localhost:4176。SaasTests)
///
/// アプリのビルドは、このプロジェクトのビルドが先に済ませる (Noren.E2E.csproj の ProjectReference)。
/// </summary>
[TestClass]
public static class AppHost
{
    public const int Port = 4173;
    public static readonly string Url = $"http://127.0.0.1:{Port}";

    /// <summary>saas のアプリの SAAS_BASE_DOMAIN。店は http://&lt;slug&gt;.localhost:4176 (Chromium は *.localhost を 127.0.0.1 に引く)</summary>
    public const string SaasBase = "localhost:4176";

    /// <summary>saas の店の origin</summary>
    public static string SaasShop(string slug) => $"http://{slug}.{SaasBase}";

    /// <summary>店の独自ドメインの e2e のドメインと origin (docs/saas.md の「PR 18」)。*.localhost なので Chromium は 127.0.0.1 に引き、安全な origin として扱う</summary>
    public const string CustomDomain = "shop.e2e.localhost";
    public static readonly string CustomOrigin = $"http://{CustomDomain}:4176";

    /// <summary>リポジトリの直下 (Noren.slnx のあるところ)</summary>
    public static readonly string Root = FindRoot();

    public static IPlaywright Playwright { get; private set; } = null!;
    public static IBrowser Browser { get; private set; } = null!;

    static Process? app;
    static Process? saas;


    /// <summary>saas のアプリの MAIL_FROM_DOMAIN。ログインのメールは noreply@login.ここ、店のメールは noreply@ここ (docs/saas.md の「PR 16」)</summary>
    public const string SaasMailDomain = "mail.test";

    /// <summary>
    /// saas のアプリが偽の SMTP に送った、最後のログインのメールのコード (届くまで待つ)。
    /// 差出人は noreply@login.&lt;MAIL_FROM_DOMAIN&gt; だけを見る。marker があれば、それを含むメールだけ
    /// </summary>
    public static async Task<string> SaasMailCode(string? marker = null)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < until)
        {
            var code = Side.Mails()
                .Where(m => m.From == $"noreply@login.{SaasMailDomain}" && (marker is null || m.Text.Contains(marker, StringComparison.Ordinal)))
                .Select(m => System.Text.RegularExpressions.Regex.Match(m.Text, @"コード: (\d{6})")).LastOrDefault(m => m.Success);
            if (code is not null) return code.Groups[1].Value;
            await Task.Delay(200);
        }
        throw new TimeoutException("ログインのメールが偽の SMTP に届かない");
    }

    static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Noren.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Noren.slnx が見つかりません");
    }

    [AssemblyInitialize]
    public static async Task Start(TestContext _)
    {
        var tmp = Path.Combine(Root, "tests", "Noren.E2E", ".tmp");
        if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        Directory.CreateDirectory(tmp);

        await Side.Start();

        var configuration = typeof(AppHost).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .First(a => a.Key == "Configuration").Value!;
        var start = App(configuration);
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

        await WaitHealthy(app, Url);

        // saas のアプリ。店は前もって作り (登録の画面はまだ無い)、別の商品を入れておく
        var saasDir = Path.Combine(tmp, "saas");
        SaasSeed.Run(new Noren.Data.SaasConfig(SaasBase, Path.Combine(saasDir, "control.db"), Path.Combine(saasDir, "shops")));
        // saas は鍵の束を包む証明書が要る (docs/saas.md の「PR 9」)。毎回作る自己署名の RSA
        var (certPath, keyPath) = (Path.Combine(saasDir, "dp.crt"), Path.Combine(saasDir, "dp.key"));
        using (var rsa = System.Security.Cryptography.RSA.Create(2048))
        {
            var cert = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=noren-e2e", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllText(certPath, cert.ExportCertificatePem());
            File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());
        }
        var saasStart = App(configuration);
        foreach (var (k, v) in new Dictionary<string, string>
        {
            ["PORT"] = "4176",
            ["HOST"] = "127.0.0.1",
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["Logging__LogLevel__Default"] = "Warning",
            ["NOREN_MODE"] = "saas",
            ["SAAS_BASE_DOMAIN"] = SaasBase,
            ["DB_PATH"] = Path.Combine(saasDir, "noren.db"),
            ["DATAPROTECTION_CERT_PATH"] = certPath,
            ["DATAPROTECTION_KEY_PATH"] = keyPath,
            // 店の管理者の Google と Microsoft も偽の IdP に向ける (本物には登録しない)
            ["GOOGLE_CLIENT_ID"] = Side.ClientId,
            ["GOOGLE_CLIENT_SECRET"] = Side.ClientSecret,
            ["GOOGLE_ISSUER"] = Side.Issuer,
            ["MICROSOFT_CLIENT_ID"] = Side.ClientId,
            ["MICROSOFT_CLIENT_SECRET"] = Side.ClientSecret,
            ["MICROSOFT_ISSUER"] = Side.MsAuthority,
            // プラットフォームの管理者は偽の Google の e2e-admin (docs/saas.md の「PR 12b」)
            ["PLATFORM_ADMINS"] = "google:e2e-admin",
            // 買う人のログインの Turnstile も偽の siteverify に向ける (docs/saas.md の「PR 11a」)
            ["TURNSTILE_SITE_KEY"] = "e2e-site-key",
            ["TURNSTILE_SECRET_KEY"] = Side.TurnstileSecret,
            ["TURNSTILE_VERIFY_URL"] = Side.TurnstileVerify,
            // プラットフォームの Stripe のキーも偽の Stripe に向ける。店は連結アカウント (docs/saas.md の「PR 13」)
            ["STRIPE_SECRET_KEY"] = "sk_test_dummy",
            ["STRIPE_WEBHOOK_SECRET"] = Helpers.WebhookSecret,
            ["STRIPE_API_URL"] = Side.Url,
            ["PLATFORM_FEE_PERCENT"] = "10",
            // 手数料の適格請求書 (docs/saas.md の「PR 15b」)。e2e では仕事 (起動の 1 分後) を待たず、管理画面の一覧だけを見る
            ["STRIPE_INVOICE_TAX_ID"] = "txi_e2e",
            ["STRIPE_INVOICE_TAX_RATE"] = "txr_e2e",
            // メールは偽の SMTP へ (本物の SES の代わり。docs/saas.md の「PR 16」)
            ["MAIL_FROM_DOMAIN"] = SaasMailDomain,
            ["SERVICE_NAME"] = "Noren E2E",
            ["SMTP_HOST"] = "127.0.0.1",
            ["SMTP_PORT"] = Side.SmtpPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["SMTP_STARTTLS"] = "false",
            ["SMTP_USER"] = "shop",
            ["SMTP_PASSWORD"] = "secret",
            // 独自ドメインは偽の Cloudflare と偽の DNS over HTTPS へ (docs/saas.md の「PR 18」)
            ["CLOUDFLARE_API_TOKEN"] = "cf-e2e",
            ["CLOUDFLARE_ZONE_ID"] = "zone-e2e",
            ["CUSTOM_DOMAIN_TARGET"] = "shops.saas.test",
            ["CLOUDFLARE_API_URL"] = Side.CloudflareApi,
            ["DNS_JSON_URL"] = Side.DnsJson,
        }) saasStart.Environment[k] = v;
        saas = Process.Start(saasStart) ?? throw new InvalidOperationException("dotnet run (saas) を起動できません");
        await WaitHealthy(saas, "http://127.0.0.1:4176");

        Playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        // *.localhost は 127.0.0.1 へ (IPv6 の ::1 を先に試して待たない)
        Browser = await Playwright.Chromium.LaunchAsync(new() { Args = ["--host-resolver-rules=MAP *.localhost 127.0.0.1"] });
    }

    static ProcessStartInfo App(string configuration)
    {
        // NOREN_E2E_APP に Native AOT で publish したアプリ (実行ファイル) を入れると、それを起動する (イメージに入るものと同じものを確かめる)。
        // 起動するところは実行ファイルのフォルダ (wwwroot と静的ファイルの目録をそこから読む。イメージの WORKDIR と同じ)
        if (Environment.GetEnvironmentVariable("NOREN_E2E_APP") is { Length: > 0 } exe)
            return new ProcessStartInfo(Path.GetFullPath(exe)) { WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(exe))!, UseShellExecute = false };
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Root,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { "run", "--project", "src/Noren", "-c", configuration, "--no-build", "--no-launch-profile" })
            start.ArgumentList.Add(arg);
        return start;
    }

    static async Task WaitHealthy(Process process, string url)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var until = DateTime.UtcNow.AddSeconds(120);
        while (DateTime.UtcNow < until)
        {
            if (process.HasExited) throw new InvalidOperationException($"アプリが起動の途中で終わった (exit {process.ExitCode})");
            try
            {
                if ((await http.GetAsync($"{url}/api/health")).IsSuccessStatusCode) return;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                // まだ起動していない
            }
            await Task.Delay(300);
        }
        throw new TimeoutException($"{url}/api/health が 120 秒のうちに返らない");
    }

    [AssemblyCleanup]
    public static async Task Stop()
    {
        if (Browser is not null) await Browser.CloseAsync();
        Playwright?.Dispose();
        foreach (var p in new[] { app, saas })
        {
            if (p is { HasExited: false })
            {
                p.Kill(entireProcessTree: true);
                await p.WaitForExitAsync();
            }
        }
        await Side.Stop();
    }
}

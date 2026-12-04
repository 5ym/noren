using System.Text.Encodings.Web;
using System.Text.Unicode;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.FileProviders;
using Noren.Components;
using Noren.Data;
using Noren.Endpoints;
using Noren.Services;

var builder = WebApplication.CreateBuilder(args);
// dotnet run (e2e) でも wwwroot の圧縮済みのファイルを読めるようにする。publish したものでは何もしない
builder.WebHost.UseStaticWebAssets();
// リクエストごとの記録は出さない (アプリの警告とエラーだけ)
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

// ポートは PORT (SvelteKit のアプリと同じ環境変数。既定 3000)。HOST があればその住所だけで待つ
var port = Env.Get("PORT") ?? "3000";
builder.WebHost.UseUrls($"http://{Env.Get("HOST") ?? "0.0.0.0"}:{port}");
// ファイルのアップロード (PUT /admin/<slug>/files/<name>) は数百 MB になる。本文の大きさは縛らない
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = null);

var db = Db.FromEnvironment();
var products = new Products(db, Products.DirFromEnvironment());
products.SeedIfEmpty();
builder.Services.AddSingleton(db);
builder.Services.AddSingleton(products);
builder.Services.AddSingleton<Settings>();
builder.Services.AddSingleton<Orders>();
builder.Services.AddSingleton<Downloads>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<Notifier>();
builder.Services.AddSingleton<StripeApi>();
builder.Services.AddSingleton<IMailSender, SmtpSender>();
builder.Services.AddSingleton<Deliverer>();
builder.Services.AddSingleton<Checkout>();
builder.Services.AddSingleton<Webhook>();
builder.Services.AddSingleton<Sessions>();
builder.Services.AddNorenOidc(OidcConfig.FromEnvironment());
// フォームの改ざん防止の鍵を DB と同じボリュームに置く。メモリだけだと、入れ替えのたびに開いていた画面のフォームが通らなくなる
builder.Services.AddDataProtection()
    .SetApplicationName("noren")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Env.Get("DB_PATH") ?? "data/noren.db"))!, "keys")));
builder.Services.AddRazorComponents();
// 既定の HtmlEncoder は ASCII の外を全部 &#x..; にするので、日本語はそのまま出す (< > & " は変わらず逃がす)
builder.Services.AddSingleton(HtmlEncoder.Create(UnicodeRanges.All));
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    // 前段 (Cloudflare Tunnel・Ingress) が付ける X-Forwarded-Proto で https を知る。
    // 前段はクラスタの中で決まった所に無いので、どこから来ても読む (Host は読まない)
    o.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();

foreach (var name in new[] { "STRIPE_SECRET_KEY", "STRIPE_WEBHOOK_SECRET" })
    if (Env.Get(name) is null) app.Logger.LogWarning("{Name} が空です。カードなどのオンライン決済は動きません", name);
// PUBLIC_URL が空だと、メールのリンク・OIDC の戻り先・Origin の確認を Host ヘッダから作る。
// Host を偽られると他人宛のメールに別のドメインが載るので、本番では必ず入れる。AllowedHosts (Host の絞り込み) には頼らない。
// 空で動いてよいのは手元 (ASPNETCORE_ENVIRONMENT=Development) だけで、それ以外は起動しない
if (Env.Get("PUBLIC_URL") is not { } publicUrl)
{
    if (!app.Environment.IsDevelopment())
        throw new InvalidOperationException("PUBLIC_URL が空です。このサイトの URL (https://shop.example など) を入れてください (空で動かせるのは ASPNETCORE_ENVIRONMENT=Development だけです)");
    app.Logger.LogWarning("PUBLIC_URL が空です。メールのリンクはリクエストの Host から作ります (Development だけ)");
}
// 間違ったまま動くと、最初の注文や Webhook で 500 になる。起動のときに止める
else if (!Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
    throw new InvalidOperationException($"PUBLIC_URL が http(s) の URL ではありません: {publicUrl}");
if (Env.Get("SMTP_HOST") is null)
    app.Logger.LogWarning("SMTP_HOST が空です。メールは送らず標準出力に出します");
if (!app.Services.GetRequiredService<OidcConfig>().Enabled)
    app.Logger.LogWarning("OIDC_ISSUER / OIDC_CLIENT_ID / OIDC_CLIENT_SECRET が揃っていません。管理画面とスタッフ画面は開けません");

app.UseForwardedHeaders();
// OIDC の戻り (/login/callback) をハンドラが受ける
app.UseAuthentication();
app.UseAuthGate();
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();
app.MapStaticAssets();
// QR の読み取りに使う zxing-wasm の JS と wasm (scan.js)。外の CDN に頼らず自分で配る。
// 手元では node_modules から、Docker のイメージでは ZXING_DIR に置いたものから
var zxing = Path.GetFullPath(Env.Get("ZXING_DIR") ?? Path.Combine(app.Environment.ContentRootPath, "..", "..", "node_modules", "zxing-wasm", "dist"));
if (Directory.Exists(zxing))
    app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(zxing), RequestPath = "/vendor/zxing" });
else
    app.Logger.LogWarning("zxing-wasm が {Dir} にありません。BarcodeDetector の無い端末では QR を読めません", zxing);
app.MapPublic();
app.MapAuth();
app.MapRazorComponents<App>();

app.Run();

/// <summary>テストから WebApplicationFactory で起動できるように公開する。</summary>
public partial class Program;

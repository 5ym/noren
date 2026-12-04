using System.Text.Encodings.Web;
using System.Text.Unicode;
using Microsoft.AspNetCore.HttpOverrides;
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
// PUBLIC_URL が空だと、メールのリンクを Host ヘッダから作る。Host を偽られると他人宛のメールに別のドメインが載るので、本番では必ず入れる
if (Env.Get("PUBLIC_URL") is not { } publicUrl)
    app.Logger.LogWarning("PUBLIC_URL が空です。メールのリンクはリクエストの Host から作ります (本番では入れてください)");
// 間違ったまま動くと、最初の注文や Webhook で 500 になる。起動のときに止める
else if (!Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out _))
    throw new InvalidOperationException($"PUBLIC_URL が URL ではありません: {publicUrl}");
if (Env.Get("SMTP_HOST") is null)
    app.Logger.LogWarning("SMTP_HOST が空です。メールは送らず標準出力に出します");

app.UseForwardedHeaders();
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();
app.MapStaticAssets();
app.MapPublic();
app.MapRazorComponents<App>();

app.Run();

/// <summary>テストから WebApplicationFactory で起動できるように公開する。</summary>
public partial class Program;

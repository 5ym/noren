using System.Text.Encodings.Web;
using System.Text.Unicode;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.FileProviders;
using Noren.Slices;
using Noren.Data;
using Noren.Endpoints;
using Noren.Services;

// セルフホストの店を取り込む運用の作業 (docs/saas.md の「PR 19」)。アプリは組まず、1 時間ごとの仕事なども動かさない
if (args is ["import-shop", .. var importArgs])
{
    Environment.ExitCode = ShopImport.RunCommand(importArgs, Console.Out);
    return;
}

var builder = WebApplication.CreateBuilder(args);
// dotnet run (e2e) でも wwwroot の圧縮済みのファイルを読めるようにする。publish したものでは何もしない
builder.WebHost.UseStaticWebAssets();
// リクエストごとの記録は出さない (アプリの警告とエラーだけ)
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

// ポートは PORT (既定 3000)。HOST があればその住所だけで待つ
var port = Env.Get("PORT") ?? "3000";
builder.WebHost.UseUrls($"http://{Env.Get("HOST") ?? "0.0.0.0"}:{port}");
// ファイルのアップロード (PUT /admin/<slug>/files/<name>) は数百 MB になる。本文の大きさは縛らない
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = null);

// 店の決め方。NOREN_MODE が無いか single なら店は 1 つ (今のまま)、saas なら Host から引く (docs/saas.md の「PR 8」)。
// 店のデータは DI にリクエストごとに入る (Data/ShopContext.cs)
var saas = SaasConfig.FromEnvironment();
if (saas is null)
{
    var shop = SingleShop.FromEnvironment();
    new Products(shop.Current.Db, shop.Current.ProductsDir).SeedIfEmpty();
    builder.Services.AddNorenShop(shop);
}
else
{
    builder.Services.AddNorenShop(sp => Shops.Open(saas, sp.GetRequiredService<ILogger<Shops>>()));
}
var oidc = OidcConfig.FromEnvironment();
builder.Services.AddNorenOidc(oidc);
builder.Services.AddResponseCompression(o => o.EnableForHttps = true);
// 門番が読む今の人。saas は auth. の窓口と Google・Microsoft (docs/saas.md の「PR 10a」「PR 10b」)
AdminIdp?[] idps = saas is null ? [] : [AdminIdp.Google(Env.Get, saas), AdminIdp.Microsoft(Env.Get, saas)];
builder.Services.AddAdminLogin(saas, oidc, idps);
// 買う人のログイン。single は BUYER_LOGIN=email、saas は Turnstile があれば auth. の窓口で、Google・Microsoft も同じクライアントで (docs/saas.md の「PR 11a」「PR 11b」)
var buyerLogin = saas is null ? BuyerLoginConfig.FromEnvironment() : new BuyerLoginConfig(false, saas.ControlPath, null);
if (saas is null) builder.Services.AddBuyerLogin(buyerLogin);
else builder.Services.AddSaasBuyerLogin(saas, TurnstileConfig.From(Env.Get, saas), Env.Get("CLIENT_IP_HEADER"), idps);
builder.Services.AddBuyerOidc(BuyerOidcConfig.FromEnvironment(buyerLogin));
// 手数料の適格請求書 (saas で Stripe のキーと STRIPE_INVOICE_TAX_ID・STRIPE_INVOICE_TAX_RATE があるとき。docs/saas.md の「PR 15b」)
if (saas?.FeeInvoice is { } feeInvoice && StripeApi.Configured)
{
    builder.Services.AddSingleton(sp => new FeeInvoices((Shops)sp.GetRequiredService<IShopResolver>(), sp.GetRequiredService<StripePlatform>(), feeInvoice, sp.GetRequiredService<ILogger<FeeInvoices>>()));
    builder.Services.AddHostedService<FeeInvoiceJob>();
}
// 店の独自ドメイン (saas で Cloudflare の設定がそろったとき。docs/saas.md の「PR 18」)
if (saas is not null && CustomDomainConfig.From(Env.Get, saas) is { } customDomains)
{
    builder.Services.AddSingleton(customDomains);
    builder.Services.AddSingleton<Cloudflare>();
    builder.Services.AddSingleton(sp => new CustomDomains((Shops)sp.GetRequiredService<IShopResolver>(), sp.GetRequiredService<Cloudflare>(), customDomains, sp.GetRequiredService<ILogger<CustomDomains>>()));
    builder.Services.AddHostedService<CustomDomainJob>();
}
// 店のデータ (scoped) を singleton が掴んだままにしていないかを、起動のときに確かめる (Development の既定と同じにする)
builder.Host.UseDefaultServiceProvider(o =>
{
    o.ValidateScopes = true;
    o.ValidateOnBuild = true;
});
// フォームの改ざん防止の鍵を DB と同じボリュームに置く (saas は control の DB の横)。メモリだけだと、入れ替えのたびに開いていた画面のフォームが通らなくなる。
// 鍵の束は DATAPROTECTION_CERT_PATH の証明書で包む (saas は必ず。docs/saas.md の「PR 9」)
builder.Services.AddNorenDataProtection(
    Path.Combine(Path.GetDirectoryName(Path.GetFullPath(saas?.ControlPath ?? Env.Get("DB_PATH") ?? "data/noren.db"))!, "keys"),
    KeyRingCerts.From(Env.Get, required: saas is not null));
builder.Services.Configure<AntiforgeryOptions>(o =>
{
    // 枠の禁止は Guard.UseFrameDeny が全部の応答に DENY で付ける (改ざん防止の SAMEORIGIN は付けない)
    o.SuppressXFrameOptionsHeader = true;
    // saas は兄弟の店から上書きされないよう __Host- にし、要求が http でも Secure
    if (saas is not null)
        o.Cookie = new Guard.SecureCookie { Name = Guard.AntiforgeryCookie, Path = "/", HttpOnly = true, SameSite = SameSiteMode.Strict, IsEssential = true };
});
builder.Services.AddAntiforgery();
builder.Services.AddSingleton<Assets>();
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

if (saas is not null)
{
    // control の DB をここで開く (版の移行に失敗すれば起動が止まる)
    app.Services.GetRequiredService<IShopResolver>();
    app.Logger.LogWarning("NOREN_MODE=saas で本物の客を受けるのは、docs/deploy.md の「saas を本番に出す前に」が済んでからです");
    if (Env.Get("SMTP_HOST") is null)
        app.Logger.LogWarning("SMTP_HOST が空です。メールは送らず標準出力に出します (SAAS_BASE_DOMAIN が localhost のときだけ)");
    if (!StripeApi.Configured)
        app.Logger.LogWarning("STRIPE_SECRET_KEY が空です。店のオンライン決済は動きません");
    else if (Env.Get("STRIPE_WEBHOOK_SECRET") is null)
        app.Logger.LogWarning("STRIPE_WEBHOOK_SECRET が空です。api. の Webhook は決済を受けられません");
    if (StripeApi.Configured && saas.FeeInvoice is null)
        app.Logger.LogWarning("STRIPE_INVOICE_TAX_ID / STRIPE_INVOICE_TAX_RATE が空です。手数料の適格請求書は出しません");
    if (!app.Services.GetRequiredService<IMembership>().Enabled)
        app.Logger.LogWarning("GOOGLE_CLIENT_ID / GOOGLE_CLIENT_SECRET も MICROSOFT_CLIENT_ID / MICROSOFT_CLIENT_SECRET も揃っていません。店の管理画面とスタッフ画面は開けません");
    if (saas.PlatformAdmins.Count == 0)
        app.Logger.LogWarning("PLATFORM_ADMINS が空です。プラットフォームの管理の画面 (app.) には誰も入れません (ログインすると 403 に入れる値が出ます)");
    if (!app.Services.GetRequiredService<BuyerLoginConfig>().Enabled)
        app.Logger.LogWarning("TURNSTILE_SITE_KEY / TURNSTILE_SECRET_KEY が揃っていません。買う人のログイン (/me) は開けません");
    if (app.Services.GetRequiredService<BuyerLoginConfig>() is { Enabled: true, IpHeader: null })
        app.Logger.LogWarning("CLIENT_IP_HEADER が空です。買う人のログインのメールに IP ごとの上限をかけません (アドレスごと・店ごとの上限だけ)");
}
else
{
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
    if (app.Services.GetRequiredService<BuyerLoginConfig>() is { Enabled: true, IpHeader: null })
        app.Logger.LogWarning("CLIENT_IP_HEADER が空です。買う人のログインのメールに IP ごとの上限をかけません (アドレスごと・店全体の上限だけ)");
    if (app.Services.GetRequiredService<BuyerOidcConfig>() is { Configured: true, Enabled: false })
        app.Logger.LogWarning("BUYER_OIDC_* は BUYER_LOGIN=email のときだけ使います (アドレスをつなぐのにメールの確認が要るため)。買う人の OIDC は閉じています");
}

app.UseForwardedHeaders();
// HTML を圧縮する (wwwroot は圧縮済みのものを配る)。よそのサイトから始まった要求には圧縮しない (BREACH)
app.UseWhen(ctx => ctx.Request.Headers["Sec-Fetch-Site"].ToString() is not ("cross-site" or "same-site"), b => b.UseResponseCompression());
// 全部の応答を枠に入れさせない (入口の 404 と /api/health にも)
app.UseFrameDeny();
// saas のログインの窓口 (auth.<SAAS_BASE_DOMAIN>)。店の入口より前の別の枝で、店のデータを使わない
if (saas is not null) app.UseAuthHost(saas);
// プラットフォームの管理者の画面 (app.<SAAS_BASE_DOMAIN>。docs/saas.md の「PR 12b」)。店の入口より前の別の枝
if (saas is not null) app.UsePlatformHost(saas);
// Stripe の Webhook の送り先 (api.<SAAS_BASE_DOMAIN>。docs/saas.md の「PR 13」)。店の入口より前の別の枝で、店はイベントの context から引く
if (saas is not null) app.UseApiHost(saas);
// Host から店を決める。認証と門番は店のデータを使うので、それより前
app.UseShop();
// 止めた店 (saas) の公開の画面と新しい注文を断る (docs/saas.md の「PR 17a」)。静的なファイルを見分けるので、MapStaticAssets の口が決まった後で読む
app.UsePauseGate();
// saas の、他所からの状態の変更を断る (店の origin が要るので入口の後)
app.UseCrossOriginGuard();
// OIDC の戻り (/login/callback) をハンドラが受ける
app.UseAuthentication();
app.UseAuthGate();
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();
app.MapStaticAssets();
// QR の読み取りに使う zxing-wasm の JS と wasm (scan.js)。外の CDN に頼らず自分で配る。
// ビルドが npm の tarball から取り出して出力の zxing/ に置く (Noren.csproj の FetchZxingWasm)。ZXING_DIR で別の場所も指せる
var zxing = Path.GetFullPath(Env.Get("ZXING_DIR") ?? Path.Combine(AppContext.BaseDirectory, "zxing"));
if (Directory.Exists(zxing))
    app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(zxing), RequestPath = Zxing.RequestPath });
else
    app.Logger.LogWarning("zxing-wasm が {Dir} にありません。BarcodeDetector の無い端末では QR を読めません", zxing);
app.MapPublic();
app.MapAuth(saas);
if (saas is not null) app.MapBuyerHandoff(saas);
app.MapBuyerOidc();
app.MapPages();

app.Run();

/// <summary>テストから WebApplicationFactory で起動できるように公開する。</summary>
public partial class Program;

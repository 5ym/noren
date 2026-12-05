using Microsoft.AspNetCore.Http.Features;
using Noren.Data;
using Noren.Services;

namespace Noren.Endpoints;

/// <summary>画面ではない URL (Webhook・ダウンロード・商品画像)。</summary>
public static class PublicEndpoints
{
    /// <summary>Webhook の本文の上限 (1 MB)</summary>
    public const long WebhookMaxBytes = 1024 * 1024;

    static IResult Text(int status, string body) => Results.Text(body, "text/plain; charset=utf-8", statusCode: status);

    /// <summary>RFC 5987 の filename*。日本語のファイル名でも壊れない形 (encodeURIComponent と同じ)</summary>
    public static string ContentDisposition(string file) =>
        $"attachment; filename*=UTF-8''{Uri.EscapeDataString(file).Replace("%21", "!").Replace("%27", "'").Replace("%28", "(").Replace("%29", ")").Replace("%2A", "*")}";

    public static void MapPublic(this WebApplication app)
    {
        // Stripe のダッシュボードの Webhook 先。扱うイベントは Services/Checkout.cs の Webhook
        app.MapPost("/api/stripe/webhook", async (HttpContext http) =>
        {
            // saas の Webhook は api. の 1 つの送り先で受ける (Services/ApiHost.cs)。店の Host のこの口は 404 (送り先を登録しまちがえたら Stripe の画面で失敗と分かる)
            if (ShopContext.Of(http)?.Origin is not null) return Text(404, "Not Found");
            var webhook = http.RequestServices.GetRequiredService<Webhook>();
            // Kestrel の本文の上限はアップロードのために外してある。Webhook の本文は数十 KB なので、
            // 署名を確かめる前に読む量をここで 1 MB に縛る (超えると Kestrel が 413 を返す)
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = WebhookMaxBytes;
            if (http.Request.ContentLength > WebhookMaxBytes) return Text(413, "本文が大きすぎます");
            // 署名は生の本文に対して付いているので、パースする前の文字列のまま渡す
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync();
            var (status, text) = await webhook.Handle(body, http.Request.Headers["Stripe-Signature"].FirstOrDefault(), Site.Origin(http.Request));
            return Text(status, text);
        }).DisableAntiforgery();

        // メールと注文ページに書いたダウンロード用のリンク
        app.MapGet("/dl/{token}/{slug}/{file}", (string token, string slug, string file, HttpContext http, Downloads downloads) =>
        {
            var (path, status) = downloads.Resolve(token, slug, file);
            if (path is null) return Text(status, status == 410 ? "ダウンロードの期限が切れています" : "ファイルが見つかりません");
            http.Response.Headers.ContentDisposition = ContentDisposition(file);
            http.Response.Headers.CacheControl = "private, no-store";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            return Results.File(path, "application/octet-stream");
        });

        // 商品の画像。URL に updatedAt を付けて出しているので長く持たせてよい
        app.MapGet("/products/{slug}/images/{name}", (string slug, string name, HttpContext http, Products products) =>
        {
            var type = Products.ImageMime(name);
            if (type is null || products.Get(slug) is null) return Text(404, "Not Found");
            var path = products.ImagePath(slug, name);
            if (!File.Exists(path)) return Text(404, "Not Found");
            http.Response.Headers.CacheControl = "public, max-age=86400";
            return Results.File(Path.GetFullPath(path), type);
        });
    }
}

using Noren.Data;

// 書き換えの途中。いまは土台 (DB・商品・注文・店の設定) と、生きているかの確認だけ。
// 画面は順に足していく (docs/dotnet-rewrite.md)。
var builder = WebApplication.CreateSlimBuilder(args);

var db = Db.FromEnvironment();
var products = new Products(db, Products.DirFromEnvironment());
products.SeedIfEmpty();
builder.Services.AddSingleton(db);
builder.Services.AddSingleton(products);
builder.Services.AddSingleton<Settings>();
builder.Services.AddSingleton<Orders>();

var app = builder.Build();

app.MapGet("/api/health", (HttpContext http) =>
{
    http.Response.Headers.CacheControl = "no-store";
    return Results.Json(new { status = "ok" });
});

app.Run();

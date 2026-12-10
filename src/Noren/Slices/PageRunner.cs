using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.StaticAssets.Infrastructure;
using Microsoft.Net.Http.Headers;
using RazorSlices;
using P = Noren.Slices.Pages;

namespace Noren.Slices;

/// <summary>
/// 画面の口と、画面を描く順。前の Blazor (MapRazorComponents。RazorComponentEndpointInvoker と EndpointHtmlRenderer) と同じ答えを返す:
/// <list type="number">
/// <item>POST はフォームの Content-Type と改ざん防止のトークンを確かめ、_handler を読む (違えば 400)</item>
/// <item>OnInitialized を走らせ、POST なら一度描いて出たフォームの名前から処理を選んで走らせる (無い名前は 400)</item>
/// <item>NavigateTo は絶対 URL の 302。NotFound() は 404 で NotFound の画面。自分で 404 にしただけなら本文を書かず、/not-found の再実行に任せる</item>
/// <item>描き切ってから書き出す (改ざん防止のクッキーとヘッダーを描く途中で付けるため)</item>
/// </list>
/// </summary>
public static class PageRunner
{
    public static void MapPages(this WebApplication app)
    {
        // Blazor の @Assets["app.css"] の代わり (MapStaticAssets の後で引く)
        app.Services.GetRequiredService<Assets>().Load(app);

        app.MapPage("/", P.Home.Create);
        app.MapPage("/about", P.About.Create);
        app.MapPage("/tokushoho", P.Tokushoho.Create);
        app.MapPage("/not-found", P.NotFound.Create);
        app.MapPage("/items/{Slug}", P.Item.Create);
        app.MapPage("/orders/{Token}", P.OrderPage.Create);
        app.MapPage("/thanks", P.Thanks.Create);
        app.MapPage("/me", P.Me.Create);
        app.MapPage("/me/link", P.Me.Create);
        app.MapPage("/login", P.Login.Create);
        app.MapPage("/invite", P.Invite.Create);
        app.MapPage("/admin", P.AdminHome.Create);
        app.MapPage("/admin/{Slug}", P.AdminProduct.Create);
        app.MapPage("/admin/orders", P.AdminOrders.Create);
        app.MapPage("/admin/settings", P.AdminSettings.Create);
        app.MapPage("/admin/members", P.AdminMembers.Create);
        app.MapPage("/admin/payments", P.AdminPayments.Create);
        app.MapPage("/admin/domain", P.AdminDomain.Create);
        app.MapPage("/staff", P.StaffHome.Create);
        app.MapPage("/staff/scan", P.StaffScan.Create);
        app.MapPage("/staff/sell", P.StaffSell.Create);
        app.MapPage("/staff/list", P.StaffList.Create);
        app.MapPage("/staff/o/{Code}", P.StaffOrder.Create);
        app.MapPage("/staff/square", P.StaffSquare.Create);
    }

    static void MapPage(this WebApplication app, string pattern, Func<RazorSlice> create) =>
        app.MapMethods(pattern, ["GET", "HEAD", "POST"], (RequestDelegate)(http => RunAsync(http, create)))
            .WithMetadata(new RequireAntiforgeryTokenAttribute());

    static async Task RunAsync(HttpContext http, Func<RazorSlice> create)
    {
        http.Response.ContentType = "text/html; charset=utf-8";
        var reExecuted = http.Features.Get<IStatusCodeReExecuteFeature>() is not null;
        // 例外の画面の中では POST を扱わない (Blazor と同じ)
        var post = HttpMethods.IsPost(http.Request.Method) && http.Features.Get<IExceptionHandlerFeature>() is null;
        string? handlerName = null;
        if (post)
        {
            if (http.Request.ContentType is not null && MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var type)
                && !type.MediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
                && !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            {
                await BadRequest(http, "The request has an incorrect Content-type.", plain: false);
                return;
            }
            if (http.Features.Get<IAntiforgeryValidationFeature>() is { IsValid: false })
            {
                await BadRequest(http, "A valid antiforgery token was not provided with the request. Add an antiforgery token, or disable antiforgery validation for this endpoint.", plain: false);
                return;
            }
            var form = await http.Request.ReadFormAsync(http.RequestAborted);
            if (form.TryGetValue("_handler", out var value))
            {
                if (value.Count != 1)
                {
                    http.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                handlerName = value[0];
            }
        }

        var encoder = http.RequestServices.GetRequiredService<HtmlEncoder>();
        var page = Page(http, create);
        try
        {
            await page.InitializeAsync();
            if (post && !reExecuted && !page.Nav.NotFoundRequested)
            {
                // 今の画面に出ているフォームだけを送れるように、一度描いて名前を集める
                await page.RenderAsync(TextWriter.Null, encoder, http.RequestAborted);
                if (string.IsNullOrEmpty(handlerName))
                {
                    await BadRequest(http, "The POST request does not specify which form is being submitted. To fix this, ensure <form> elements have a @formname attribute with any unique value, or pass a FormName parameter if using <EditForm>.", plain: true);
                    return;
                }
                if (page.Handler(handlerName) is not { } handler)
                {
                    await BadRequest(http, $"Cannot submit the form '{handlerName}' because no form on the page currently has that name.", plain: true);
                    return;
                }
                page.ClearForms();
                await handler();
            }
        }
        catch (NavigationRedirect redirect)
        {
            http.Response.Redirect(redirect.Location);
            return;
        }

        if (page.Nav.NotFoundRequested)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            page = Page(http, P.NotFound.Create);
            await page.InitializeAsync();
        }
        else if (http.Response.StatusCode == StatusCodes.Status404NotFound && !reExecuted)
        {
            // 画面が自分で 404 にしただけ。本文を書かず、/not-found の再実行に任せる (Blazor と同じ)
            http.Response.ContentType = null;
            return;
        }

        page.ClearForms();
        using var html = new StringWriter();
        try
        {
            await page.RenderAsync(html, encoder, http.RequestAborted);
        }
        catch (NavigationRedirect redirect)
        {
            // 描いている途中の NavigateTo も転送にする (全部描いてから書くので、まだ何も送っていない)
            http.Response.Redirect(redirect.Location);
            return;
        }
        await http.Response.WriteAsync(HtmlWhitespace.Restore(HtmlWhitespace.Trim(html.ToString()), http), http.RequestAborted);
    }

    static PageSlice Page(HttpContext http, Func<RazorSlice> create)
    {
        var page = (PageSlice)create();
        page.HttpContext = http;
        return page;
    }

    /// <summary>Blazor と同じく、開発のときだけ理由を本文に書く</summary>
    static Task BadRequest(HttpContext http, string message, bool plain)
    {
        http.Response.StatusCode = StatusCodes.Status400BadRequest;
        if (plain) http.Response.ContentType = "text/plain";
        return http.RequestServices.GetRequiredService<IHostEnvironment>().IsDevelopment()
            ? http.Response.WriteAsync(message)
            : Task.CompletedTask;
    }
}

/// <summary>静的なファイルの指紋つきの URL (Blazor の @Assets["app.css"] の代わり)。知らない名前はそのまま返す</summary>
public sealed class Assets
{
    // アプリ (WebApplication) ごとに持つ (DI の singleton)。テストで何個立てても混ざらない
    Dictionary<string, string> routes = [];

    public string Url(string label) => routes.GetValueOrDefault(label, label);

    internal void Load(IEndpointRouteBuilder app)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var d in StaticAssetsEndpointDataSourceHelper.ResolveStaticAssetDescriptors(app, null))
            foreach (var p in d.Properties)
                if (p.Name == "label")
                    map[p.Value] = d.Route;
        routes = map;
    }
}

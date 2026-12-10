using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Http.Extensions;
using RazorSlices;

namespace Noren.Slices;

/// <summary>
/// 画面 (Slices/Pages の .cshtml) の土台。前の Blazor の static SSR がしていたことを、同じ順と同じ答えで受け持つ (docs/dotnet-rewrite.md)。
/// <list type="bullet">
/// <item>OnInitialized → (POST なら) フォームの名前 (_handler) で選んだ処理 → 描く。転送は 302、Nav.NotFound() は 404 で NotFound の画面</item>
/// <item>Title と Description と NoIndex は PageTitle と HeadContent の代わり。本文を描いたあとに頭を書くので、本文の中で決めてよい</item>
/// <item>フォームは <see cref="Form(string, Func{Task})"/> で名前と処理を結ぶ (@formname と @onsubmit の代わり)</item>
/// </list>
/// </summary>
public abstract class PageSlice : RazorSlice, IUsesLayout<MainLayout, PageSlice>
{
    public PageSlice LayoutModel => this;

    /// <summary>今のリクエスト (PageRunner が描く前に入れる)</summary>
    protected HttpContext Http => HttpContext ?? throw new InvalidOperationException("HttpContext がありません");

    /// <summary>DI から引く (@inject の代わり。@inject は描くときにしか入らないので、OnInitialized で使えない)</summary>
    protected T Service<T>() where T : notnull => Http.RequestServices.GetRequiredService<T>();

    /// <summary>NavigationManager の代わり</summary>
    public Navigation Nav => nav ??= new Navigation(Http);
    Navigation? nav;

    /// <summary>静的なファイルの指紋つきの URL (Blazor の @Assets["app.css"] の代わり)</summary>
    public string Asset(string label) => Service<Assets>().Url(label);

    /// <summary>&lt;title&gt;。null なら店の名前 (MainLayout)</summary>
    public string? Title { get; set; }

    /// <summary>&lt;meta name="description"&gt;。null なら店のひとこと (MainLayout)</summary>
    public string? Description { get; set; }

    /// <summary>検索に載せない (&lt;meta name="robots" content="noindex"&gt;。店のひとことの description は出さない)</summary>
    public bool NoIndex { get; set; }

    // 真偽の属性 (checked="@x" など) は、前の Blazor と同じく true を checked="" で書く (RazorSlices は checked="checked")。
    // 値が 1 つの属性かどうかは BeginWriteAttribute で覚える (値が複数なら文字として書く。RazorSlices と同じ)
    bool singleAttribute;

    protected override void BeginWriteAttribute(string name, string prefix, int prefixOffset, string suffix, int suffixOffset, int attributeValuesCount)
    {
        singleAttribute = attributeValuesCount == 1;
        base.BeginWriteAttribute(name, prefix, prefixOffset, suffix, suffixOffset, attributeValuesCount);
    }

    protected new void WriteAttributeValue(string prefix, int prefixOffset, bool value, int valueOffset, int valueLength, bool isLiteral) =>
        WriteAttributeValue(prefix, prefixOffset, (bool?)value, valueOffset, valueLength, isLiteral);

    protected new void WriteAttributeValue(string prefix, int prefixOffset, bool? value, int valueOffset, int valueLength, bool isLiteral)
    {
        if (singleAttribute && value == true && prefix.Length == 0) base.WriteAttributeValue(prefix, prefixOffset, "", valueOffset, valueLength, isLiteral);
        else base.WriteAttributeValue(prefix, prefixOffset, value, valueOffset, valueLength, isLiteral);
    }

    protected virtual void OnInitialized() { }

    protected virtual Task OnInitializedAsync() => Task.CompletedTask;

    internal async Task InitializeAsync()
    {
        OnInitialized();
        await OnInitializedAsync();
    }

    readonly Dictionary<string, Func<Task>> handlers = new(StringComparer.Ordinal);

    internal void ClearForms() => handlers.Clear();

    internal Func<Task>? Handler(string name) => handlers.GetValueOrDefault(name);

    /// <summary>
    /// フォームの頭 (&lt;form&gt; のすぐ内側に置く)。名前の hidden と改ざん防止のトークンを書き、送られたときの処理を結ぶ。
    /// 描いたフォームの名前だけが送れる (描いていないフォームの名前で送られたら 400。Blazor と同じ)
    /// </summary>
    protected IHtmlContent Form(string name, Func<Task> handler)
    {
        if (!handlers.TryAdd(name, handler))
            throw new InvalidOperationException($"フォームの名前 '{name}' が 1 つの画面に 2 つあります");
        return new HtmlContentBuilder()
            .AppendHtml("<input type=\"hidden\" name=\"_handler\" value=\"")
            .Append(name)
            .AppendHtml("\" />")
            .AppendHtml(AntiforgeryToken());
    }

    /// <inheritdoc cref="Form(string, Func{Task})"/>
    protected IHtmlContent Form(string name, Action handler) => Form(name, () =>
    {
        handler();
        return Task.CompletedTask;
    });

    /// <summary>改ざん防止のトークンの hidden (Blazor の &lt;AntiforgeryToken /&gt;)。描くときにクッキーを付けるので、PageRunner は書き出す前に描き切る</summary>
    protected IHtmlContent AntiforgeryToken()
    {
        // 1 つのリクエストで 1 回だけ作る (前の Blazor と同じ。2 回目は Cache-Control を上書きしたという警告がログに出る)
        if (Http.Items[typeof(AntiforgeryTokenSet)] is not AntiforgeryTokenSet tokens)
            Http.Items[typeof(AntiforgeryTokenSet)] = tokens = Service<IAntiforgery>().GetAndStoreTokens(Http);
        return new HtmlContentBuilder()
            .AppendHtml("<input type=\"hidden\" name=\"")
            .Append(tokens.FormFieldName)
            .AppendHtml("\" value=\"")
            .Append(tokens.RequestToken ?? "")
            .AppendHtml("\" />");
    }

    /// <summary>action の無いフォームの送り先 (今のパスとクエリ。Blazor が @formname のフォームに付けていたもの)</summary>
    protected string Action => new System.Uri(Nav.Uri, UriKind.Absolute).PathAndQuery;

    /// <summary>route の値 (/items/{Slug} の Slug など)</summary>
    protected string Route(string name) => Http.GetRouteValue(name)?.ToString() ?? "";

    /// <summary>クエリの値 ([SupplyParameterFromQuery] の代わり)。無ければ null</summary>
    protected string? Query(string name) => Http.Request.Query.TryGetValue(name, out var v) ? v.ToString() : null;

    /// <summary>送られたフォームの値。無ければ null</summary>
    protected string? FormValue(string name) =>
        Http.Request.HasFormContentType && Http.Request.Form.TryGetValue(name, out var v) ? v.ToString() : null;
}

/// <summary>
/// NavigationManager の代わり (static SSR で使っていた分だけ)。NavigateTo は投げて今の処理を止め、PageRunner が 302 にする
/// </summary>
public sealed class Navigation(HttpContext http)
{
    /// <summary>scheme://host/pathbase/ (Blazor の EndpointHtmlRenderer と同じ作り方)</summary>
    public string BaseUri { get; } = UriHelper.BuildAbsolute(http.Request.Scheme, http.Request.Host, http.Request.PathBase) is var b && b.EndsWith('/') ? b : b + "/";

    /// <summary>今の絶対 URL</summary>
    public string Uri { get; } = UriHelper.BuildAbsolute(http.Request.Scheme, http.Request.Host, http.Request.PathBase, http.Request.Path, http.Request.QueryString);

    /// <summary>BaseUri から見た相対の URL (頭の / は付かない)</summary>
    public string ToBaseRelativePath(string uri) =>
        uri.StartsWith(BaseUri, StringComparison.Ordinal) ? uri[BaseUri.Length..]
        : (uri + "/") == BaseUri ? ""
        : throw new ArgumentException($"'{uri}' は BaseUri の外です");

    /// <summary>絶対 URL にする</summary>
    public System.Uri ToAbsoluteUri(string uri) => new(new System.Uri(BaseUri), uri);

    /// <summary>転送する (Blazor と同じく、絶対 URL の 302)</summary>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public void NavigateTo(string uri) => throw new NavigationRedirect(ToAbsoluteUri(uri).AbsoluteUri);

    /// <summary>404 で NotFound の画面を出す (今の画面は描かない)</summary>
    public void NotFound() => NotFoundRequested = true;

    internal bool NotFoundRequested { get; private set; }
}

/// <summary>NavigateTo が投げる。PageRunner が受けて 302 にする</summary>
public sealed class NavigationRedirect(string location) : Exception(location)
{
    public string Location { get; } = location;
}

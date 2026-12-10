using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Noren.E2E;

/// <summary>
/// 画面の HTML の写し (書き換えの前後で見比べる道具。NOREN_E2E_SNAPSHOTS=1 のときだけ撮る)。snapshots/ に状態コードと本文を置く
/// </summary>
[NotInParallel(Serial)]
public class SnapshotTests : E2ETest
{
    static readonly string Dir = Path.Combine(AppHost.Root, "snapshots");

    async Task Take(string name, string url)
    {
        if (url.StartsWith("http", StringComparison.Ordinal))
        {
            // *.localhost は Chromium の中でだけ引けるので、ブラウザで開いて生の本文を取る (転送は辿る)
            var r = await Page.GotoAsync(url);
            await File.WriteAllTextAsync(Path.Combine(Dir, name + ".html"), $"<!-- {r?.Status} {url} -> {Page.Url} -->\n" + await r!.TextAsync());
            return;
        }
        var res = await Page.APIRequest.GetAsync(url, new() { MaxRedirects = 0 });
        var body = await res.TextAsync();
        var head = $"<!-- {res.Status} {url} {res.Headers.GetValueOrDefault("location")} cache={res.Headers.GetValueOrDefault("cache-control")} ref={res.Headers.GetValueOrDefault("referrer-policy")} ct={res.Headers.GetValueOrDefault("content-type")} -->\n";
        await File.WriteAllTextAsync(Path.Combine(Dir, name + ".html"), head + body);
    }

    async Task Post(string name, string url, string handler, Dictionary<string, string> fields)
    {
        // 画面を開いてトークンを取り、ブラウザから送る (改ざん防止のクッキーとトークンが要る)
        await Page.GotoAsync(url);
        var form = Page.Locator($"form:has(input[name=_handler][value='{handler}'])").First;
        foreach (var (k, v) in fields) await (k.StartsWith("css:", StringComparison.Ordinal) ? form.Locator(k[4..]) : form.Locator($"[name='{k}']")).EvaluateAllAsync<object>("(es, v) => es.forEach(e => { e.removeAttribute('required'); e.removeAttribute('pattern'); e.removeAttribute('min'); e.value = v; })", v);
        var response = await Page.RunAndWaitForResponseAsync(() => form.EvaluateAsync("f => f.submit()"), r => r.Request.Method == "POST");
        await Page.WaitForLoadStateAsync();
        var body = await Page.ContentAsync();
        await File.WriteAllTextAsync(Path.Combine(Dir, name + ".post.html"), $"<!-- {response?.Status} {Page.Url} -->\n" + body);
    }


    /// <summary>見比べるための形 (空白・属性の順・論理属性の書き方・コメント・改ざん防止のトークン・この回の注文の番号をならす)</summary>
    const string NormalizeJs = """
        ([html, vars]) => {
          for (const [k, v] of vars) if (v) html = html.split(v).join(k);
          const doc = new DOMParser().parseFromString(html, 'text/html');
          const out = [];
          const walk = (n, d) => {
            if (n.nodeType === 3) { const t = n.textContent.replace(/\s+/g, ' '); out.push(' '.repeat(d) + '#' + t); return; }
            if (n.nodeType !== 1) return;
            const attrs = [...n.attributes].map(a => {
              let v = a.value;
              if (a.name === 'value' && n.getAttribute('name') === '__RequestVerificationToken') v = 'TOKEN';
              return a.name + '=' + JSON.stringify(v);
            }).sort();
            out.push(' '.repeat(d) + '<' + n.tagName.toLowerCase() + (attrs.length ? ' ' + attrs.join(' ') : ''));
            for (const c of (n.tagName === 'TEMPLATE' ? n.content : n).childNodes) walk(c, d + 1);
          };
          walk(doc.documentElement, 0);
          return out.join('\n');
        }
        """;

    async Task NormalizeDir(string dir)
    {
        var vars = File.Exists(Path.Combine(dir, "_vars.txt"))
            ? File.ReadAllLines(Path.Combine(dir, "_vars.txt")).Select(l => l.Split('\t')).Where(p => p.Length == 2).Select(p => new[] { p[0], p[1] }).ToArray()
            : [];
        await Page.GotoAsync("about:blank");
        foreach (var file in Directory.GetFiles(dir, "*.html"))
        {
            var html = await File.ReadAllTextAsync(file);
            var first = html.IndexOf('\n');
            var norm = await Page.EvaluateAsync<string>(NormalizeJs, new object[] { html[(first + 1)..], vars });
            await File.WriteAllTextAsync(Path.ChangeExtension(file, ".norm"), html[..first] + "\n" + norm + "\n");
        }
    }

    [Test]
    [Timeout(300_000)]
    public async Task Normalize(CancellationToken cancellationToken)
    {
        if (Environment.GetEnvironmentVariable("NOREN_E2E_NORMALIZE_DIR") is not { Length: > 0 } dir) return;
        await NormalizeDir(dir);
    }

    [Test]
    [Timeout(300_000)]
    public async Task Snapshots(CancellationToken cancellationToken)
    {
        if (Environment.GetEnvironmentVariable("NOREN_E2E_SNAPSHOTS") != "1") return;
        Directory.CreateDirectory(Dir);
        await Helpers.Reserve(Page, "snap@example.test", "写し 太郎");
        var order = new Uri(Page.Url).AbsolutePath;
        var code = (await Page.Locator("code").Last.TextContentAsync())?.Trim();
        await File.WriteAllTextAsync(Path.Combine(Dir, "_vars.txt"), $"ORDER\t{order.Split('/')[^1]}\nCODE\t{code}\n");

        foreach (var (name, path) in new[]
        {
            ("s-top", "/"), ("s-item-goods", "/items/sample-tshirt"), ("s-item-download", "/items/sample-guide"), ("s-item-ticket", "/items/sample-ticket"),
            ("s-about", "/about"), ("s-tokushoho", "/tokushoho"), ("s-notfound", "/not-found"), ("s-item-missing", "/items/nope"), ("s-nowhere", "/nowhere"),
            ("s-order", order), ("s-order-new", order + "?new=1"), ("s-order-missing", "/orders/nope"), ("s-me", "/me"), ("s-me-link", "/me/link?t=abc"),
            ("s-thanks-bad", "/thanks?session_id=x"), ("s-invite", "/invite?t=x"), ("s-staff-anon", "/staff"),
        })
            await Take(name, path);
        await Post("s-item-error", "/items/sample-tshirt", "buy", new() { ["css:input[type=number]"] = "0" });
        await Post("s-me-email-bad", "/me", "email", new() { ["email"] = "bad" });

        await Helpers.Login(Page);
        foreach (var (name, path) in new[]
        {
            ("s-admin", "/admin"), ("s-admin-tshirt", "/admin/sample-tshirt"), ("s-admin-guide", "/admin/sample-guide"), ("s-admin-missing", "/admin/nope"),
            ("s-admin-orders", "/admin/orders"), ("s-admin-settings", "/admin/settings"), ("s-admin-members", "/admin/members"),
            ("s-staff", "/staff"), ("s-staff-scan", "/staff/scan"), ("s-staff-order", $"/staff/o/{code}"), ("s-staff-order-sold", $"/staff/o/{code}?sold=1"),
            ("s-staff-list-ticket", "/staff/list?kind=ticket"), ("s-staff-list-goods", "/staff/list?kind=goods"), ("s-staff-sell", "/staff/sell"),
            ("s-staff-square", "/staff/square"), ("s-staff-square-err", "/staff/square?com.squareup.pos.ERROR_DESCRIPTION=%E5%A4%B1%E6%95%97"),
            ("s-item-admin", "/items/sample-guide"),
        })
            await Take(name, path);
        await Post("s-admin-create-error", "/admin", "create", new() { ["slug"] = "BAD SLUG", ["name"] = "x", ["price"] = "1" });
        await Post("s-admin-settings-error", "/admin/settings", "settings", new() { ["name"] = "" });
        await Post("s-admin-product-error", "/admin/sample-tshirt", "remove", new() { ["confirm"] = "nope" });
        await Post("s-staff-scan-error", "/staff/scan", "code", new() { ["code"] = "nope" });
        await Post("s-staff-sell-error", "/staff/sell", "sell", new());

        // saas
        var a = AppHost.SaasShop("a");
        foreach (var (name, path) in new[]
        {
            ("a-top", a + "/"), ("a-item", a + "/items/only-a"), ("a-item-free", a + "/items/free-a"), ("a-me", a + "/me"), ("a-login", a + "/login?to=/admin"),
            ("a-invite", a + "/invite?t=x"), ("a-tokushoho", a + "/tokushoho"), ("a-notfound", a + "/nope"), ("draft-item", AppHost.SaasShop("draft") + "/items/only-draft"),
        })
            await Take(name, path);
        Side.NextRole = "admin";
        await Page.GotoAsync(a + "/admin");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(a + "/admin");
        foreach (var (name, path) in new[]
        {
            ("a-admin", a + "/admin"), ("a-admin-members", a + "/admin/members"), ("a-admin-payments", a + "/admin/payments"), ("a-admin-orders", a + "/admin/orders"),
            ("a-admin-settings", a + "/admin/settings"), ("a-admin-product", a + "/admin/only-a"), ("a-staff", a + "/staff"),
        })
            await Take(name, path);
        var dom = AppHost.SaasShop("dom");
        await Page.GotoAsync(dom + "/admin");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Google でログイン" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(dom + "/admin");
        await Take("dom-admin-domain", dom + "/admin/domain");
        await Post("a-members-invite-bad", a + "/admin/members", "invite", new() { ["email"] = "bad" });
    }
}

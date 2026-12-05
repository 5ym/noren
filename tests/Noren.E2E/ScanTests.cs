using System.Text.RegularExpressions;
using static Microsoft.Playwright.Assertions;

namespace Noren.E2E;

/// <summary>
/// e2e のブラウザ (Linux の Chromium) には BarcodeDetector もカメラも無い。
/// そこで注文ページの QR を絵にして、scan.ts (wwwroot/js/scan.js) が使う Worker (data-worker の URL。zxing-wasm、自分のサーバの wasm) に直接読ませる。
/// </summary>
[NotInParallel(Serial)]
[RetryOnCi]
public class ScanTests : E2ETest
{
    [Test]
    [DisplayName("QR の読み取り: zxing-wasm の Worker が、自分のサーバから配った wasm で注文の QR を読む")]
    public async Task ReadsQrWithZxingWorker()
    {
        await Helpers.Reserve(Page, "scan@example.test", "読取 太郎");
        var code = await Helpers.CodeOn(Page);
        var svg = await Page.Locator(".qr svg").EvaluateAsync<string>("(e) => e.outerHTML");

        await Helpers.Login(Page, "staff");
        await Page.GotoAsync("/staff/scan");
        var wasm = Page.WaitForResponseAsync(r => r.Url.EndsWith("/vendor/zxing/reader/zxing_reader.wasm", StringComparison.Ordinal));
        var text = await Page.EvaluateAsync<string?>("""
            async (markup) => {
              const img = new Image(360, 360);
              img.src = `data:image/svg+xml;charset=utf-8,${encodeURIComponent(markup)}`;
              await img.decode();
              const canvas = document.createElement("canvas");
              canvas.width = 400;
              canvas.height = 400;
              const ctx = canvas.getContext("2d");
              ctx.fillStyle = "#fff";
              ctx.fillRect(0, 0, 400, 400);
              ctx.drawImage(img, 20, 20, 360, 360);
              const image = ctx.getImageData(0, 0, 400, 400);
              const root = document.querySelector("[data-scanner]");
              const worker = new Worker(root.dataset.worker);
              worker.postMessage({ init: { base: root.dataset.zxingBase, script: root.dataset.zxing, wasm: root.dataset.wasm } });
              return new Promise((resolve) => {
                worker.onmessage = (e) => resolve(e.data);
                worker.postMessage({ image }, [image.data.buffer]);
              });
            }
            """, svg);
        await Assert.That(text).Matches(new Regex($"/staff/o/{code}$"));
        await Assert.That((await wasm).Status).IsEqualTo(200);
    }

    [Test]
    [DisplayName("QR の読み取り: zxing-wasm の置き場の外の URL を渡すと、Worker は読み込まずに error を出す")]
    public async Task WorkerRejectsOutsideVendor()
    {
        await Helpers.Login(Page, "staff");
        await Page.GotoAsync("/staff/scan");
        var message = await Page.EvaluateAsync<string>("""
            () => {
              const root = document.querySelector("[data-scanner]");
              const worker = new Worker(root.dataset.worker);
              return new Promise((resolve) => {
                worker.onerror = (e) => {
                  e.preventDefault();
                  resolve(e.message);
                };
                worker.postMessage({ init: { base: root.dataset.zxingBase, script: "https://example.com/x.js", wasm: root.dataset.wasm } });
              });
            }
            """);
        await Assert.That(message).Contains("の下にありません");
    }
}

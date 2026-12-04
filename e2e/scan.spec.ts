import { expect, test } from "@playwright/test";

import { login } from "./helpers";

// e2e のブラウザ (Linux の Chromium) には BarcodeDetector もカメラも無い。
// そこで注文ページの QR を絵にして、scan.js が使う Worker (zxing-wasm、自分のサーバの wasm) に直接読ませる。
test("QR の読み取り: zxing-wasm の Worker が、自分のサーバから配った wasm で注文の QR を読む", async ({
  page,
}) => {
  await page.goto("/items/sample-ticket");
  await page.getByLabel("一般", { exact: true }).fill("1");
  await page
    .getByText(/当日払いで予約する/)
    .first()
    .click();
  await page.getByLabel(/^メールアドレス/).fill("scan@example.test");
  await page.getByLabel("お名前").fill("読取 太郎");
  await page.getByRole("button", { name: "当日払いで予約する" }).click();
  await expect(page).toHaveURL(/\/orders\//);
  const code = (await page.locator("code.code").textContent())?.trim();
  const svg = await page.locator(".qr svg").evaluate((e) => e.outerHTML);

  await login(page, "staff");
  await page.goto("/staff/scan");
  const wasm = page.waitForResponse((r) =>
    r.url().endsWith("/vendor/zxing/reader/zxing_reader.wasm"),
  );
  const text = await page.evaluate(async (markup) => {
    const img = new Image(360, 360);
    img.src = `data:image/svg+xml;charset=utf-8,${encodeURIComponent(markup)}`;
    await img.decode();
    const canvas = document.createElement("canvas");
    canvas.width = 400;
    canvas.height = 400;
    const ctx = canvas.getContext("2d") as CanvasRenderingContext2D;
    ctx.fillStyle = "#fff";
    ctx.fillRect(0, 0, 400, 400);
    ctx.drawImage(img, 20, 20, 360, 360);
    const image = ctx.getImageData(0, 0, 400, 400);
    const root = document.querySelector("[data-scanner]") as HTMLElement;
    const worker = new Worker("/js/qr-worker.js");
    worker.postMessage({
      init: { script: root.dataset.zxing, wasm: root.dataset.wasm },
    });
    return new Promise<string | null>((resolve) => {
      worker.onmessage = (e) => resolve(e.data);
      worker.postMessage({ image }, [image.data.buffer]);
    });
  }, svg);
  expect(text).toMatch(new RegExp(`/staff/o/${code}$`));
  expect((await wasm).status()).toBe(200);
});

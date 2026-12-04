import { expect, type Page, test } from "@playwright/test";

import { login } from "./helpers";

/**
 * 画面の写し。.NET への書き換えの前後で見比べるため、画面ごとに広い画面 (明るい・暗い) と
 * スマホの幅 (明るい) で撮り、screens/ に置く。CI は artifact で上げる。
 * 何かを確かめるテストではないので、撮れれば通る。
 */
const SIZES = [
  { tag: "wide-light", width: 1280, height: 800, scheme: "light" },
  { tag: "wide-dark", width: 1280, height: 800, scheme: "dark" },
  { tag: "phone-light", width: 390, height: 844, scheme: "light" },
] as const;

async function shoot(page: Page, name: string, path: string) {
  for (const s of SIZES) {
    await page.setViewportSize({ width: s.width, height: s.height });
    await page.emulateMedia({ colorScheme: s.scheme });
    await page.goto(path);
    await page.screenshot({
      path: `screens/${name}-${s.tag}.png`,
      fullPage: true,
    });
  }
}

test("画面の写し", async ({ page }) => {
  test.setTimeout(180_000);
  // 注文ページ (QR が出る) を作る
  await page.goto("/items/sample-ticket");
  await page.getByLabel("一般", { exact: true }).fill("1");
  await page
    .getByText(/当日払いで予約する/)
    .first()
    .click();
  await page.getByLabel(/^メールアドレス/).fill("screens@example.test");
  await page.getByLabel("お名前").fill("見本 太郎");
  await page.getByRole("button", { name: "当日払いで予約する" }).click();
  await expect(page).toHaveURL(/\/orders\//);
  const order = new URL(page.url()).pathname;
  const code = (await page.locator("code").last().textContent())?.trim();

  for (const [name, path] of [
    ["top", "/"],
    ["item-goods", "/items/sample-tshirt"],
    ["item-download", "/items/sample-guide"],
    ["about", "/about"],
    ["tokushoho", "/tokushoho"],
    ["order", order],
  ] as const) {
    await shoot(page, name, path);
  }

  await login(page);
  for (const [name, path] of [
    ["admin", "/admin"],
    ["admin-product", "/admin/sample-tshirt"],
    ["admin-orders", "/admin/orders"],
    ["admin-settings", "/admin/settings"],
    ["staff", "/staff"],
    ["staff-scan", "/staff/scan"],
    ["staff-order", `/staff/o/${code}`],
    ["staff-list", "/staff/list?kind=ticket"],
    ["staff-sell", "/staff/sell"],
  ] as const) {
    await shoot(page, name, path);
  }
});

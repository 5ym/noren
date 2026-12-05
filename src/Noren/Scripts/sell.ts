// 当日販売の画面。数量から合計を目安として出す (記録する金額はサーバが今の値段で出す)。
// Square の会計待ちを作ったら、そのまま Square POS を開く (開かないときは画面のボタン)。

import { attr, data } from "./dom.js";

const form = document.querySelector<HTMLFormElement>("form[data-sell]");
const total = form?.querySelector<HTMLElement>("[data-total]");
const yen = new Intl.NumberFormat("ja-JP");

function sum(form: HTMLFormElement, total: HTMLElement) {
  let s = 0;
  for (const input of form.querySelectorAll<HTMLInputElement>(
    "input[data-price]",
  )) {
    const n = Math.floor(Number(input.value));
    // 数量の上限は欄の max (Razor が Catalog.MaxCount から出す)
    if (Number.isFinite(n) && n > 0)
      s +=
        Number(data(input, "price")) * Math.min(n, Number(attr(input, "max")));
  }
  total.textContent = `¥${yen.format(s)}`;
}

if (form && total) {
  form.addEventListener("input", () => sum(form, total));
  sum(form, total);
  // 二度押しで 2 件の会計を作らない
  form.addEventListener("submit", () => {
    setTimeout(() => {
      for (const b of form.querySelectorAll("button")) b.disabled = true;
    });
  });
}

const square =
  document.querySelector<HTMLElement>("[data-square]")?.dataset.square;
if (square) location.href = square;

// 当日販売の画面。数量から合計を目安として出す (記録する金額はサーバが今の値段で出す)。
// Square の会計待ちを作ったら、そのまま Square POS を開く (開かないときは画面のボタン)。

const form = document.querySelector("[data-sell]");
const total = form?.querySelector("[data-total]");
const yen = new Intl.NumberFormat("ja-JP");

function sum() {
  let s = 0;
  for (const input of form.querySelectorAll("input[data-price]")) {
    const n = Math.floor(Number(input.value));
    if (Number.isFinite(n) && n > 0)
      s += Number(input.dataset.price) * Math.min(n, 99);
  }
  total.textContent = `¥${yen.format(s)}`;
}

if (form && total) {
  form.addEventListener("input", sum);
  sum();
  // 二度押しで 2 件の会計を作らない
  form.addEventListener("submit", () => {
    setTimeout(() =>
      form.querySelectorAll("button").forEach((b) => (b.disabled = true)),
    );
  });
}

const square = document.querySelector("[data-square]")?.dataset.square;
if (square) location.href = square;

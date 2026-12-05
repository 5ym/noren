// 商品の編集画面 (Components/Pages/Admin/AdminProduct.razor) の手伝い。
// - 画像を選んだらすぐ送る
// - 通常価格を入れると、割引率の予告を出す
// - 送るファイルを PUT で 1 つずつ流す。進み具合と中止のボタンを出す

import { data, one } from "./dom.js";

for (const input of document.querySelectorAll<HTMLInputElement>(
  "input[data-autosubmit]",
)) {
  input.addEventListener("change", () => {
    if (input.files?.length) input.form?.requestSubmit();
  });
}

/**
 * 割引率 (%)。公開側の Catalog.OffPercent (Domain/Product.cs) と同じに出す。
 * Math.Round の既定は偶数への丸め (62.5 → 62) なので、Math.round (62.5 → 63) ではなくそれに合わせる
 */
const offPercent = (price: number, listPrice: number): number => {
  const x = (1 - price / listPrice) * 100;
  const r = Math.round(x);
  return r - x === 0.5 && r % 2 !== 0 ? r - 1 : r;
};

const prices = document.querySelector<HTMLElement>("[data-prices]");
if (prices) {
  const price = one(prices, 'input[name="price"]', HTMLInputElement);
  const list = one(prices, 'input[name="listPrice"]', HTMLInputElement);
  const off = one(prices, "[data-off]", HTMLElement);
  const show = () => {
    const p = Number(price.value) || 0;
    const l = list.value === "" ? null : Number(list.value) || 0;
    // 公開側は割引率が 0 (四捨五入で 0) なら出さない
    const percent = l !== null && l > p ? offPercent(p, l) : 0;
    off.hidden = percent <= 0;
    if (!off.hidden) off.textContent = `${percent}%OFF と出ます`;
  };
  prices.addEventListener("input", show);
  show();
}

const upload = document.querySelector<HTMLElement>("[data-upload]");
if (upload) {
  const base = data(upload, "upload");
  const input = one(upload, 'input[type="file"]', HTMLInputElement);
  const box = one(upload, ".upload-progress", HTMLElement);
  const bar = one(box, "progress", HTMLProgressElement);
  const name = one(box, ".upload-name", HTMLElement);
  const pct = one(box, ".upload-pct", HTMLElement);
  const bytes = one(box, ".upload-bytes", HTMLElement);
  const failure = one(upload, ".upload-error", HTMLElement);
  let current: XMLHttpRequest | null = null;
  one(box, ".upload-abort", HTMLButtonElement).addEventListener("click", () =>
    current?.abort(),
  );

  const size = (n: number) =>
    n >= 1024 ** 3
      ? `${(n / 1024 ** 3).toFixed(2)} GB`
      : n >= 1024 ** 2
        ? `${(n / 1024 ** 2).toFixed(1)} MB`
        : `${Math.ceil(n / 1024)} KB`;

  // fetch には送信の進み具合が無いので XMLHttpRequest。数百 MB〜数 GB のカタログを送る間、
  // 何 % まで行ったかと、詰まったときに止める手段が要る
  const put = (file: File, index: number, count: number) =>
    new Promise<{ ok: boolean; message: string }>((resolve) => {
      const xhr = new XMLHttpRequest();
      current = xhr;
      xhr.open("PUT", base + encodeURIComponent(file.name));
      // .iso のように MIME を知らない拡張子は file.type が空。必ず付ける
      xhr.setRequestHeader(
        "content-type",
        file.type || "application/octet-stream",
      );
      name.textContent =
        count > 1 ? `${index} / ${count} ${file.name}` : file.name;
      const draw = (loaded: number, total: number) => {
        const p = total ? Math.floor((loaded / total) * 100) : 0;
        bar.value = p;
        pct.textContent = `${p}%`;
        bytes.textContent = `${size(loaded)} / ${size(total)}${p >= 100 ? " サーバで保存しています" : ""}`;
      };
      draw(0, file.size);
      xhr.upload.onprogress = (e) => {
        if (e.lengthComputable) draw(e.loaded, e.total);
      };
      xhr.onload = () =>
        resolve({
          ok: xhr.status >= 200 && xhr.status < 300,
          message: xhr.responseText.slice(0, 200),
        });
      xhr.onerror = () => resolve({ ok: false, message: "通信に失敗しました" });
      xhr.onabort = () => resolve({ ok: false, message: "中止しました" });
      xhr.send(file);
    });

  input.addEventListener("change", async () => {
    const files = [...(input.files ?? [])];
    if (files.length === 0) return;
    failure.hidden = true;
    box.hidden = false;
    input.disabled = true;
    for (const [i, file] of files.entries()) {
      const res = await put(file, i + 1, files.length);
      if (!res.ok) {
        failure.textContent = `${file.name}: ${res.message}`;
        failure.hidden = false;
        box.hidden = true;
        input.disabled = false;
        input.value = "";
        return;
      }
    }
    // 一覧と「販売中」の表示を新しくする。POST のあとの画面でも送り直さないように GET で開き直す
    location.href = location.pathname;
  });
}

// 商品の編集画面 (Components/Pages/Admin/AdminProduct.razor) の手伝い。
// - 画像を選んだらすぐ送る
// - 通常価格を入れると、割引率の予告を出す
// - 送るファイルを PUT で 1 つずつ流す。進み具合と中止のボタンを出す

for (const input of document.querySelectorAll("input[data-autosubmit]")) {
  input.addEventListener("change", () => {
    if (input.files?.length) input.form?.requestSubmit();
  });
}

const prices = document.querySelector("[data-prices]");
if (prices) {
  const price = prices.querySelector('input[name="price"]');
  const list = prices.querySelector('input[name="listPrice"]');
  const off = prices.querySelector("[data-off]");
  const show = () => {
    const p = Number(price.value) || 0;
    const l = list.value === "" ? null : Number(list.value) || 0;
    off.hidden = !(l !== null && l > p);
    if (!off.hidden)
      off.textContent = `${Math.round((1 - p / l) * 100)}%OFF と出ます`;
  };
  prices.addEventListener("input", show);
  show();
}

const upload = document.querySelector("[data-upload]");
if (upload) {
  const input = upload.querySelector('input[type="file"]');
  const box = upload.querySelector(".upload-progress");
  const bar = box.querySelector("progress");
  const name = box.querySelector(".upload-name");
  const pct = box.querySelector(".upload-pct");
  const bytes = box.querySelector(".upload-bytes");
  const failure = upload.querySelector(".upload-error");
  let current = null;
  box
    .querySelector(".upload-abort")
    .addEventListener("click", () => current?.abort());

  const size = (n) =>
    n >= 1024 ** 3
      ? `${(n / 1024 ** 3).toFixed(2)} GB`
      : n >= 1024 ** 2
        ? `${(n / 1024 ** 2).toFixed(1)} MB`
        : `${Math.ceil(n / 1024)} KB`;

  // fetch には送信の進み具合が無いので XMLHttpRequest。数百 MB〜数 GB のカタログを送る間、
  // 何 % まで行ったかと、詰まったときに止める手段が要る
  const put = (file, index, count) =>
    new Promise((resolve) => {
      const xhr = new XMLHttpRequest();
      current = xhr;
      xhr.open("PUT", upload.dataset.upload + encodeURIComponent(file.name));
      // .iso のように MIME を知らない拡張子は file.type が空。必ず付ける
      xhr.setRequestHeader(
        "content-type",
        file.type || "application/octet-stream",
      );
      name.textContent =
        count > 1 ? `${index} / ${count} ${file.name}` : file.name;
      const draw = (loaded, total) => {
        const p = total ? Math.floor((loaded / total) * 100) : 0;
        bar.value = p;
        pct.textContent = `${p}%`;
        bytes.textContent = `${size(loaded)} / ${size(total)}${p >= 100 ? " サーバで保存しています" : ""}`;
      };
      draw(0, file.size);
      xhr.upload.onprogress = (e) =>
        e.lengthComputable && draw(e.loaded, e.total);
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

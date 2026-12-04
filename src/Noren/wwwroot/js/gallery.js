// 商品ページの画像。JS が無いときは画像そのものへのリンクのまま動く。
// 小さい画像を押すと大きい画像を差し替え、大きい画像を押すとダイアログで拡大する。
for (const box of document.querySelectorAll("[data-gallery]")) {
  const shot = box.querySelector("[data-zoom]");
  if (!shot) continue;
  const big = shot.querySelector("img");
  for (const thumb of box.querySelectorAll("[data-thumb]")) {
    thumb.addEventListener("click", (e) => {
      e.preventDefault();
      shot.href = thumb.href;
      big.src = thumb.href;
      for (const t of box.querySelectorAll("[data-thumb]")) {
        t.removeAttribute("aria-current");
      }
      thumb.setAttribute("aria-current", "true");
    });
  }
  shot.addEventListener("click", (e) => {
    e.preventDefault();
    const dialog = document.createElement("dialog");
    dialog.className = "zoom";
    dialog.setAttribute("aria-label", "画像の拡大");
    const img = document.createElement("img");
    img.src = shot.href;
    img.alt = big.alt;
    const form = document.createElement("form");
    form.method = "dialog";
    const close = document.createElement("button");
    close.type = "submit";
    close.setAttribute("aria-label", "閉じる");
    close.textContent = "✕";
    form.append(close);
    dialog.append(img, form);
    // 画像の外 (幕) を押しても閉じる
    dialog.addEventListener("click", (ev) => {
      if (ev.target === dialog) dialog.close();
    });
    dialog.addEventListener("close", () => dialog.remove());
    document.body.append(dialog);
    dialog.showModal();
  });
}

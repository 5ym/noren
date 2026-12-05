// 説明のエディタ (Components/Shared/RichEditor.razor)。contenteditable に書式のボタンを足し、
// 中身の HTML を hidden input に写す。送った HTML はサーバで sanitize する。
// execCommand は非推奨だが、どのブラウザでも動き、元に戻す (Ctrl+Z) の履歴も保たれる。

import { one } from "./dom.js";

const RENAME = { B: "strong", I: "em", STRIKE: "s", DIV: "p" };

/** ブラウザが作る b・i・strike・div を、公開側と同じ strong・em・s・p に揃える */
function normalize(area: HTMLElement) {
  for (const [from, to] of Object.entries(RENAME)) {
    for (const el of area.querySelectorAll(from)) {
      const next = document.createElement(to);
      while (el.firstChild) next.append(el.firstChild);
      el.replaceWith(next);
    }
  }
}

/** 押されたのがボタン (の中) なら、そのボタン */
const buttonOf = (e: Event) =>
  e.target instanceof Element
    ? e.target.closest<HTMLButtonElement>("button")
    : null;

function setup(root: HTMLElement) {
  const area = one(root, ".editor-area", HTMLElement);
  const input = one(root, 'input[type="hidden"]', HTMLInputElement);
  const bar = one(root, ".editor-bar", HTMLElement);
  const sync = () => {
    normalize(area);
    input.value = (area.textContent ?? "").trim() === "" ? "" : area.innerHTML;
  };

  // ボタンを押しても編集域の選択を失わない
  bar.addEventListener("mousedown", (e) => {
    if (buttonOf(e)) e.preventDefault();
  });
  bar.addEventListener("click", (e) => {
    const button = buttonOf(e);
    if (!button) return;
    area.focus();
    if (button.dataset.cmd) {
      document.execCommand(button.dataset.cmd);
    } else if (button.dataset.block) {
      document.execCommand("formatBlock", false, `<${button.dataset.block}>`);
    } else if ("link" in button.dataset) {
      const current = getSelection()
        ?.anchorNode?.parentElement?.closest("a")
        ?.getAttribute("href");
      const url = prompt(
        "リンク先の URL (空にすると外します)",
        current ?? "https://",
      );
      if (url === null) return;
      if (!url.trim() || url.trim() === "https://")
        document.execCommand("unlink");
      else document.execCommand("createLink", false, url.trim());
    }
    sync();
  });
  area.addEventListener("input", sync);
  // 空になったら段落を 1 つ置く (Enter で p が続くように)
  area.addEventListener("focus", () => {
    if (area.innerHTML.trim() === "") area.innerHTML = "<p><br></p>";
  });
  input.form?.addEventListener("submit", sync);
  sync();
}

document.execCommand("defaultParagraphSeparator", false, "p");
document.querySelectorAll<HTMLElement>("[data-editor]").forEach(setup);

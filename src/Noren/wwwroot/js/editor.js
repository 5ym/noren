// 説明のエディタ (Components/Shared/RichEditor.razor)。contenteditable に書式のボタンを足し、
// 中身の HTML を hidden input に写す。送った HTML はサーバで sanitize する。
// execCommand は非推奨だが、どのブラウザでも動き、元に戻す (Ctrl+Z) の履歴も保たれる。

const RENAME = { B: "strong", I: "em", STRIKE: "s", DIV: "p" };

/** ブラウザが作る b・i・strike・div を、公開側と同じ strong・em・s・p に揃える */
function normalize(area) {
  for (const [from, to] of Object.entries(RENAME)) {
    for (const el of area.querySelectorAll(from)) {
      const next = document.createElement(to);
      while (el.firstChild) next.append(el.firstChild);
      el.replaceWith(next);
    }
  }
}

function setup(root) {
  const area = root.querySelector(".editor-area");
  const input = root.querySelector('input[type="hidden"]');
  const sync = () => {
    normalize(area);
    input.value = area.textContent.trim() === "" ? "" : area.innerHTML;
  };

  // ボタンを押しても編集域の選択を失わない
  root.querySelector(".editor-bar").addEventListener("mousedown", (e) => {
    if (e.target.closest("button")) e.preventDefault();
  });
  root.querySelector(".editor-bar").addEventListener("click", (e) => {
    const button = e.target.closest("button");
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
document.querySelectorAll("[data-editor]").forEach(setup);

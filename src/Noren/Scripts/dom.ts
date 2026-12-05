// 画面のスクリプトで共通の手伝い。
// サーバ (C#) が決める値 (番号の形・URL の形・数量の上限など) はスクリプトに写さず、Razor が data-* や
// 属性で出したものをここで読む。C# の側だけが元になる。

/** 要る data-* を読む (name は dataset のキー、data-zxing-base なら zxingBase)。無ければ例外 (Razor の出し忘れにすぐ気づく) */
export function data(el: HTMLElement, name: string): string {
  const value = el.dataset[name];
  if (value === undefined) throw new Error(`data-* (${name}) がありません`);
  return value;
}

/** 要る属性 (max など) を読む。無いか空なら例外 */
export function attr(el: Element, name: string): string {
  const value = el.getAttribute(name);
  if (!value) throw new Error(`${name} 属性がありません`);
  return value;
}

/**
 * root の下の selector に合う最初の要素。無いか、型が違えば例外。
 * 画面 (Razor) にあるはずの要素なので、無ければ画面とスクリプトが食い違っている
 */
export function one<T extends Element>(
  root: ParentNode,
  selector: string,
  type: abstract new (...args: never[]) => T,
): T {
  const el = root.querySelector(selector);
  if (!(el instanceof type))
    throw new Error(`${selector} が無いか、${type.name} ではありません`);
  return el;
}

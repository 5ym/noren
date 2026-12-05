// scan.ts から使う、zxing-wasm で QR を読む Worker。映像の表示を止めないように読み取りをここで動かす。
// zxing-wasm の IIFE (読み取りだけ) を importScripts で読み、wasm も自分のサーバから取る。
// importScripts を使うので module ではなく普通のスクリプト (import・export を書かない)。

/** zxing-wasm の置き場 (同じオリジンの /vendor/zxing/)。init で受け取る */
let zxingBase: string | null = null;

/** 同じオリジンの zxingBase の下なら、その URL。それ以外は null */
const vendor = (s: string) => {
  if (zxingBase === null) return null;
  const u = new URL(s, self.location.origin);
  return u.origin === self.location.origin && u.pathname.startsWith(zxingBase)
    ? u.href
    : null;
};

self.onmessage = async (e: MessageEvent<QrRequest>) => {
  const reply = (text: QrResponse) => self.postMessage(text);
  if ("init" in e.data) {
    const { init } = e.data;
    // 読むのは自分のサーバの /vendor/zxing/ だけ (よそのスクリプトを読み込まない)
    zxingBase = init.base.endsWith("/") ? init.base : `${init.base}/`;
    const script = vendor(init.script);
    const wasm = vendor(init.wasm);
    if (!script || !wasm) return;
    importScripts(script);
    ZXingWASM.prepareZXingModule({
      overrides: {
        locateFile: (path, prefix) =>
          path.endsWith(".wasm") ? wasm : prefix + path,
      },
    });
    return;
  }
  try {
    const results = await ZXingWASM.readBarcodes(e.data.image, {
      formats: ["QRCode"],
      tryHarder: true,
      maxNumberOfSymbols: 1,
    });
    reply(results[0]?.text || null);
  } catch {
    reply(null);
  }
};

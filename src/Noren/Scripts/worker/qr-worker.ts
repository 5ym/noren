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

/** 映像の 1 枚を読む。読めなければ null を返す */
const read = async (image: ImageData) => {
  const reply = (text: QrResponse) => self.postMessage(text);
  try {
    const results = await ZXingWASM.readBarcodes(image, {
      formats: ["QRCode"],
      tryHarder: true,
      maxNumberOfSymbols: 1,
    });
    reply(results[0]?.text || null);
  } catch {
    reply(null);
  }
};

// init は同期で動かす。投げた例外は Worker の error になり、scan.ts の worker.onerror に届く
// (async の中で投げると、どこにも届かない Promise の reject になる)
self.onmessage = (e: MessageEvent<QrRequest>) => {
  if (!("init" in e.data)) {
    void read(e.data.image);
    return;
  }
  const { init } = e.data;
  // 読むのは自分のサーバの /vendor/zxing/ だけ (よそのスクリプトを読み込まない)
  zxingBase = init.base.endsWith("/") ? init.base : `${init.base}/`;
  const script = vendor(init.script);
  const wasm = vendor(init.wasm);
  // 合わなければ例外にして、scan.ts の worker.onerror で画面に出す (黙って読めないままにしない)
  if (!script || !wasm)
    throw new Error(`zxing-wasm の URL が ${zxingBase} の下にありません`);
  importScripts(script);
  ZXingWASM.prepareZXingModule({
    overrides: {
      locateFile: (path, prefix) =>
        path.endsWith(".wasm") ? wasm : prefix + path,
    },
  });
};

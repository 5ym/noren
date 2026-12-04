// scan.js から使う、zxing-wasm で QR を読む Worker。映像の表示を止めないように読み取りをここで動かす。
// zxing-wasm の IIFE (読み取りだけ) を importScripts で読み、wasm も自分のサーバから取る。

/* global ZXingWASM, importScripts */

/** 同じオリジンの /vendor/zxing/ の下なら、その URL。それ以外は null */
const vendor = (s) => {
  const u = new URL(String(s), self.location.origin);
  return u.origin === self.location.origin &&
    u.pathname.startsWith("/vendor/zxing/")
    ? u.href
    : null;
};

self.onmessage = async (e) => {
  const { init, image } = e.data;
  if (init) {
    // 読むのは自分のサーバの /vendor/zxing/ だけ (よそのスクリプトを読み込まない)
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
    const results = await ZXingWASM.readBarcodes(image, {
      formats: ["QRCode"],
      tryHarder: true,
      maxNumberOfSymbols: 1,
    });
    self.postMessage(results[0]?.text || null);
  } catch {
    self.postMessage(null);
  }
};

// scan.js から使う、zxing-wasm で QR を読む Worker。映像の表示を止めないように読み取りをここで動かす。
// zxing-wasm の IIFE (読み取りだけ) を importScripts で読み、wasm も自分のサーバから取る。

/* global ZXingWASM, importScripts */

self.onmessage = async (e) => {
  const { init, image } = e.data;
  if (init) {
    importScripts(init.script);
    ZXingWASM.prepareZXingModule({
      overrides: {
        locateFile: (path, prefix) =>
          path.endsWith(".wasm") ? init.wasm : prefix + path,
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

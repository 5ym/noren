// scan.ts と worker/qr-worker.ts の間で受け渡すもの (どちらの tsconfig もこのファイルを読む)

/** 最初に 1 回送る。zxing-wasm の置き場 (Razor が C# の Zxing から出す) */
interface QrInit {
  init: {
    /** これより下の URL だけを読む (/vendor/zxing/) */
    base: string;
    /** zxing-wasm の IIFE (読み取りだけ) */
    script: string;
    /** zxing-wasm の wasm */
    wasm: string;
  };
}

/** 映像の 1 枚 */
interface QrImage {
  image: ImageData;
}

type QrRequest = QrInit | QrImage;

/** 読めた文字列。読めなければ null */
type QrResponse = string | null;

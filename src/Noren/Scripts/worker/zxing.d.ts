// zxing-wasm の IIFE (dist/iife/reader/index.js) が置くグローバルの ZXingWASM のうち、qr-worker.ts が使うものだけ。
// 元は zxing-wasm 3.1.8 の dist/es/reader/index.d.ts・share.d.ts・bindings/readerOptions.d.ts・bindings/readResult.d.ts。
// 版を上げたら、使っているところの形が変わっていないかを見る (README の「zxing-wasm」)

declare namespace ZXingWASM {
  /** Emscripten の Module のうち、上書きするもの (share.d.ts の ZXingModuleOverrides = Partial<EmscriptenModule>) */
  interface ZXingModuleOverrides {
    locateFile?: (url: string, scriptDirectory: string) => string;
  }

  interface PrepareZXingModuleOptions {
    overrides?: ZXingModuleOverrides;
    /** true なら今すぐ読み込み、Promise を返す。false (既定) なら最初に読むときまで待つ */
    fireImmediately?: false;
  }

  /** bindings/readerOptions.d.ts の ReaderOptions の一部 */
  interface ReaderOptions {
    /** 読む形 (BarcodeFormat の名前)。[] ならすべて */
    formats?: string[];
    tryHarder?: boolean;
    maxNumberOfSymbols?: number;
  }

  /** bindings/readResult.d.ts の ReadResult の一部 */
  interface ReadResult {
    isValid: boolean;
    error: string;
    format: string;
    text: string;
  }

  function prepareZXingModule(options?: PrepareZXingModuleOptions): void;

  function readBarcodes(
    input: Blob | ArrayBuffer | Uint8Array | ImageData,
    readerOptions?: ReaderOptions,
  ): Promise<ReadResult[]>;
}

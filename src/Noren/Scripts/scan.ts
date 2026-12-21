// スタッフの「QR を読む」。カメラの映像から QR を読み、注文の画面 (/staff/o/<番号>) を開く。
// 端末に BarcodeDetector があればそれで読み、無い端末 (iOS の Safari など) や BarcodeDetector が
// 例外を出したときは zxing-wasm を Worker で動かす (docs/dotnet-rewrite.md)。
// zxing-wasm の JS と wasm は自分のサーバから配る (/vendor/zxing/)。
// 番号の形・注文の画面の URL・zxing-wasm の置き場は、Razor (StaffScan.cshtml) が C# の OrderCode と Zxing から
// data-* で出す。ここには写さない。

import { data } from "./dom.js";

/** BarcodeDetector (lib.dom にまだ無い)。使うところだけ */
interface BarcodeDetectorClass {
  new (options: { formats: string[] }): {
    detect(source: ImageBitmapSource): Promise<{ rawValue: string }[]>;
  };
  getSupportedFormats(): Promise<string[]>;
}

declare global {
  interface Window {
    BarcodeDetector?: BarcodeDetectorClass;
  }
}

type Reader = () => Promise<string | null>;

const root = document.querySelector<HTMLElement>("[data-scanner]");
const msg = root?.querySelector<HTMLElement>("[data-msg]");

const say = (text: string) => {
  if (msg) msg.textContent = text;
};

/** 読んだ文字列から番号を取り出す。URL (/staff/o/<番号>) でも番号だけでもよい (C# の OrderCode.FromScan と同じ) */
function codeFrom(text: string, code: RegExp, orderPath: string) {
  const t = text.trim();
  if (code.test(t)) return t;
  try {
    const path = new URL(t).pathname;
    const rest = path.startsWith(orderPath) ? path.slice(orderPath.length) : "";
    return code.test(rest) ? rest : null;
  } catch {
    return null;
  }
}

/** BarcodeDetector で読む。使えなければ null */
async function nativeReader(video: HTMLVideoElement): Promise<Reader | null> {
  const Detector = window.BarcodeDetector;
  if (!Detector) return null;
  try {
    const formats = await Detector.getSupportedFormats();
    if (!formats.includes("qr_code")) return null;
    const detector = new Detector({ formats: ["qr_code"] });
    return async () => (await detector.detect(video))[0]?.rawValue ?? null;
  } catch {
    return null;
  }
}

/** zxing-wasm を Worker で動かして読む。映像の 1 枚を ImageData にして渡す */
function workerReader(root: HTMLElement, video: HTMLVideoElement): Reader {
  const worker = new Worker(data(root, "worker"));
  const canvas = document.createElement("canvas");
  const ctx = canvas.getContext("2d", { willReadFrequently: true });
  const send = (message: QrRequest, transfer: Transferable[] = []) =>
    worker.postMessage(message, transfer);
  // Worker を読み込めない・zxing-wasm を起動できないときは、画面に出し、それからは読めなかったのと同じに扱う
  let broken = false;
  let pending: ((text: QrResponse) => void) | null = null;
  worker.onerror = () => {
    broken = true;
    say("QR を読む仕組みを起動できませんでした。下の番号で開いてください。");
    pending?.(null);
    pending = null;
  };
  send({
    init: {
      base: data(root, "zxingBase"),
      script: data(root, "zxing"),
      wasm: data(root, "wasm"),
    },
  });
  return () =>
    new Promise((resolve) => {
      const w = video.videoWidth;
      const h = video.videoHeight;
      // Worker が起動できなかったときと、2D の canvas が使えない端末では読めない (読めなかったのと同じに扱う)
      if (broken || !w || !h || !ctx) return resolve(null);
      canvas.width = w;
      canvas.height = h;
      ctx.drawImage(video, 0, 0, w, h);
      const image = ctx.getImageData(0, 0, w, h);
      pending = resolve;
      worker.onmessage = (e: MessageEvent<QrResponse>) => {
        pending = null;
        resolve(e.data);
      };
      send({ image }, [image.data.buffer]);
    });
}

async function start(root: HTMLElement) {
  const video = root.querySelector("video");
  if (!video) return;
  // nosemgrep: javascript_dos_rule-non-literal-regexp -- 型はサーバーが描いた data 属性 (自分の設定の正規表現。利用者の入力ではない)
  const code = new RegExp(data(root, "codePattern"));
  const orderPath = data(root, "orderPath");
  if (!navigator.mediaDevices?.getUserMedia) {
    say("この端末ではカメラを使えません。下の番号で開いてください。");
    return;
  }
  let stream: MediaStream;
  try {
    stream = await navigator.mediaDevices.getUserMedia({
      video: { facingMode: "environment" },
      audio: false,
    });
  } catch (e) {
    say(
      `カメラを起動できませんでした${e instanceof Error ? `: ${e.message}` : ""}`,
    );
    return;
  }
  video.srcObject = stream;
  await video.play().catch(() => {});
  root.classList.add("live");
  const stop = () => {
    for (const t of stream.getTracks()) t.stop();
  };
  // 画面を離れたらカメラを止める
  addEventListener("pagehide", stop);

  let read = (await nativeReader(video)) ?? workerReader(root, video);
  let fallback = false;
  let done = false;
  const tick = async () => {
    if (done) return;
    let text: string | null = null;
    try {
      text = await read();
    } catch {
      // BarcodeDetector が 1 回でも例外を出したら、この画面ではずっと zxing-wasm で読む
      if (!fallback) {
        fallback = true;
        read = workerReader(root, video);
      }
    }
    if (text) {
      const found = codeFrom(text, code, orderPath);
      if (found) {
        done = true;
        stop();
        location.href = orderPath + found;
        return;
      }
      say("この店の QR コードではないか、正しく読み取れませんでした。");
    }
    setTimeout(tick, 150);
  };
  void tick();
}

if (root) void start(root);

// スタッフの「QR を読む」。カメラの映像から QR を読み、/staff/o/<番号> を開く。
// 端末に BarcodeDetector があればそれで読み、無い端末 (iOS の Safari など) や BarcodeDetector が
// 例外を出したときは zxing-wasm を Worker で動かす (docs/dotnet-rewrite.md)。
// zxing-wasm の JS と wasm は自分のサーバから配る (/vendor/zxing/)。

const root = document.querySelector("[data-scanner]");
const video = root?.querySelector("video");
const msg = root?.querySelector("[data-msg]");

// 受け取り・入場の番号の形 (Domain/Order.cs の OrderCode と同じ)
const CODE = /^[A-HJ-NP-Za-km-z2-9]{12}$/;

/** 読んだ文字列から番号を取り出す。URL (/staff/o/<番号>) でも番号だけでもよい */
function codeFrom(text) {
  const t = text.trim();
  if (CODE.test(t)) return t;
  try {
    const m = new URL(t).pathname.match(/^\/staff\/o\/([A-Za-z0-9]+)$/);
    return m && CODE.test(m[1]) ? m[1] : null;
  } catch {
    return null;
  }
}

const say = (text) => {
  if (msg) msg.textContent = text;
};

/** BarcodeDetector で読む。使えなければ null */
async function nativeReader() {
  if (!("BarcodeDetector" in window)) return null;
  try {
    const formats = await window.BarcodeDetector.getSupportedFormats();
    if (!formats.includes("qr_code")) return null;
    const detector = new window.BarcodeDetector({ formats: ["qr_code"] });
    return async () => (await detector.detect(video))[0]?.rawValue ?? null;
  } catch {
    return null;
  }
}

/** zxing-wasm を Worker で動かして読む。映像の 1 枚を ImageData にして渡す */
function workerReader() {
  const worker = new Worker("/js/qr-worker.js");
  const canvas = document.createElement("canvas");
  const ctx = canvas.getContext("2d", { willReadFrequently: true });
  worker.postMessage({
    init: { script: root.dataset.zxing, wasm: root.dataset.wasm },
  });
  return () =>
    new Promise((resolve) => {
      const w = video.videoWidth;
      const h = video.videoHeight;
      if (!w || !h) return resolve(null);
      canvas.width = w;
      canvas.height = h;
      ctx.drawImage(video, 0, 0, w, h);
      const image = ctx.getImageData(0, 0, w, h);
      worker.onmessage = (e) => resolve(e.data);
      worker.postMessage({ image }, [image.data.buffer]);
    });
}

async function start() {
  if (!root || !video) return;
  if (!navigator.mediaDevices?.getUserMedia) {
    say("この端末ではカメラを使えません。下の番号で開いてください。");
    return;
  }
  let stream;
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
  // 画面を離れたらカメラを止める
  addEventListener("pagehide", () =>
    stream.getTracks().forEach((t) => t.stop()),
  );

  let read = (await nativeReader()) ?? workerReader();
  let fallback = false;
  let done = false;
  const tick = async () => {
    if (done) return;
    let text = null;
    try {
      text = await read();
    } catch {
      // BarcodeDetector が 1 回でも例外を出したら、この画面ではずっと zxing-wasm で読む
      if (!fallback) {
        fallback = true;
        read = workerReader();
      }
    }
    if (text) {
      const code = codeFrom(text);
      if (code) {
        done = true;
        stream.getTracks().forEach((t) => t.stop());
        location.href = `/staff/o/${code}`;
        return;
      }
      say("この店の QR コードではないか、正しく読み取れませんでした。");
    }
    setTimeout(tick, 150);
  };
  tick();
}

start();

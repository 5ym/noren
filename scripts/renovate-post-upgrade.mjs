// Renovate の postUpgradeTasks から呼ぶ (renovate.json)。版を上げた枝で、src/Noren/Noren.csproj の
// *Integrity を新しい版の npm の dist.integrity に書き換える。ビルドはこの値と tarball の sha512 を照らす。
// 動くのは Renovate のコンテナの中、リポジトリの直下。許可は danything/gitops の deploy/renovate/renovate.yaml の
// RENOVATE_ALLOWED_COMMANDS。手で動かしてもよい: node scripts/renovate-post-upgrade.mjs
import { readFileSync, writeFileSync } from "node:fs";

const FILE = "src/Noren/Noren.csproj";
const PLATFORMS = [
  "linux-x64",
  "linux-arm64",
  "win32-x64",
  "win32-arm64",
  "darwin-x64",
  "darwin-arm64",
];
// プロパティの頭 → 版のプロパティと npm のパッケージ (OS と CPU ごとなら platform を付ける)
const DEPS = [
  {
    prefix: "ZxingWasmIntegrity",
    version: "ZxingWasmVersion",
    pkg: () => "zxing-wasm",
  },
  {
    prefix: "TypeScriptIntegrity",
    version: "TypeScriptVersion",
    pkg: (p) => `@typescript/typescript-${p}`,
  },
];
const pascal = (p) =>
  p
    .split("-")
    .map((s) => s[0].toUpperCase() + s.slice(1))
    .join("");

async function integrity(pkg, version) {
  const r = await fetch(`https://registry.npmjs.org/${pkg}/${version}`, {
    signal: AbortSignal.timeout(30e3),
  });
  if (!r.ok)
    throw new Error(`${pkg}@${version} を npm から読めなかった: ${r.status}`);
  const i = (await r.json()).dist?.integrity;
  if (!/^sha512-[A-Za-z0-9+/]+={0,2}$/.test(i ?? ""))
    throw new Error(
      `${pkg}@${version} の dist.integrity が sha512 でない: ${i}`,
    );
  return i;
}

let xml = readFileSync(FILE, "utf8");
for (const d of DEPS) {
  const version = xml.match(
    // nosemgrep: javascript_dos_rule-non-literal-regexp -- d.version は DEPS の固定の値
    new RegExp(`<${d.version}>([^<]+)</${d.version}>`),
  )?.[1];
  if (!version) throw new Error(`${FILE} に ${d.version} が無い`);
  const names = xml.includes(`<${d.prefix}>`)
    ? [[d.prefix, null]]
    : PLATFORMS.map((p) => [d.prefix + pascal(p), p]);
  for (const [name, p] of names) {
    // nosemgrep: javascript_dos_rule-non-literal-regexp -- name は DEPS と PLATFORMS の固定の値から作る
    const re = new RegExp(`<${name}>[^<]*</${name}>`);
    if (!re.test(xml)) throw new Error(`${FILE} に ${name} が無い`);
    const value = await integrity(d.pkg(p), version);
    xml = xml.replace(re, `<${name}>${value}</${name}>`);
  }
}
writeFileSync(FILE, xml);

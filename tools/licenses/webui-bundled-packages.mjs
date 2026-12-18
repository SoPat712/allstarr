// Prints the npm packages whose code ends up in the WebUI's production bundle, one JSON object per line with the
// package's name, version, license and address. It runs the WebUI's own build with source maps on, reads which
// node_modules files the browser bundle was made from, and removes the maps again. devDependencies count only when
// their code is bundled (bits-ui, Lucide, Svelte's runtime); build tools do not. Run it from webui/ after npm ci.
import { readdir, readFile, rm } from "node:fs/promises";
import { createRequire } from "node:module";
import path from "node:path";
import { pathToFileURL } from "node:url";

const webui = process.cwd();
// Vite comes from the WebUI's own node_modules, not from beside this script.
const { build } = await import(pathToFileURL(createRequire(path.join(webui, "package.json")).resolve("vite")).href);
// SvelteKit builds the browser bundle in a second pass that rereads vite.config.ts but keeps this source-map choice.
await build({ root: webui, logLevel: "error", build: { sourcemap: true } });

async function* files(folder) {
  for (const entry of await readdir(folder, { withFileTypes: true })) {
    const full = path.join(folder, entry.name);
    if (entry.isDirectory()) yield* files(full);
    else yield full;
  }
}

const client = path.join(webui, ".svelte-kit", "output", "client");
const roots = new Map();
let css = "";
for await (const file of files(client)) {
  if (file.endsWith(".css")) css += await readFile(file, "utf8");
  if (!file.endsWith(".map")) continue;
  const map = JSON.parse(await readFile(file, "utf8"));
  for (const source of map.sources ?? []) {
    const full = path.resolve(path.dirname(file), map.sourceRoot ?? "", source);
    const at = full.lastIndexOf(`${path.sep}node_modules${path.sep}`);
    if (at < 0) continue;
    const base = full.slice(0, at + "/node_modules/".length);
    const parts = full.slice(base.length).split(path.sep);
    const name = parts[0].startsWith("@") ? `${parts[0]}/${parts[1]}` : parts[0];
    roots.set(name, path.join(base, name));
  }
}
// Tailwind's generated stylesheet carries Tailwind's own base styles and banner, but has no source map.
if (/tailwindcss v\d/.test(css)) roots.set("tailwindcss", path.join(webui, "node_modules", "tailwindcss"));

// The maps are only for this list; nothing with source maps should be served.
for (const folder of [path.join(webui, ".svelte-kit", "output"), path.join(webui, "build")]) {
  try { for await (const file of files(folder)) if (file.endsWith(".map")) await rm(file); } catch { /* folder absent */ }
}

const rows = [];
for (const [name, root] of roots) {
  const manifest = JSON.parse(await readFile(path.join(root, "package.json"), "utf8"));
  let license = typeof manifest.license === "string" ? manifest.license : manifest.license?.type ?? (manifest.licenses ?? []).map(item => item.type).join(" OR ");
  let licenseSource = "package.json";
  if (!license) {
    // Some packages ship a LICENSE file but leave the field out; read the file's first line.
    const file = (await readdir(root)).find(entry => /^licen[cs]e/i.test(entry));
    const first = file ? (await readFile(path.join(root, file), "utf8")).split("\n")[0].trim() : "";
    license = /^MIT\b/i.test(first) ? "MIT" : /^ISC\b/i.test(first) ? "ISC" : /Apache License/i.test(first) ? "Apache-2.0" : "UNKNOWN";
    licenseSource = file ?? "none";
  }
  const repository = (typeof manifest.repository === "string" ? manifest.repository : manifest.repository?.url ?? "")
    .replace(/^git\+/, "").replace(/\.git$/, "").replace(/^github:/, "https://github.com/").replace(/^git:\/\//, "https://").replace(/^([\w.-]+\/[\w.-]+)$/, "https://github.com/$1");
  rows.push({ name, version: manifest.version, license, licenseSource, url: manifest.homepage ?? (repository || `https://www.npmjs.com/package/${name}`) });
}
rows.sort((a, b) => a.name.localeCompare(b.name));
for (const row of rows) console.log(JSON.stringify(row));

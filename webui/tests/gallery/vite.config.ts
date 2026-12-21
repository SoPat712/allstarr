import { fileURLToPath } from "node:url";
import { svelte } from "@sveltejs/vite-plugin-svelte";
import tailwindcss from "@tailwindcss/vite";
import { defineConfig } from "vite";

// The component gallery: every shared piece in its worst cases on one page. It is a separate Vite app, so the
// dashboard's own build never sees it: `npm run build` and the bundle budgets are unchanged, and production has no
// address that reaches it. Open it with `npm run gallery`; tests/component-gallery.e2e.ts builds and measures it.
const webui = fileURLToPath(new URL("../../", import.meta.url));

export default defineConfig({
  root: fileURLToPath(new URL(".", import.meta.url)),
  // The same Svelte compiler and Tailwind the dashboard builds with; SvelteKit itself isn't needed for one page.
  plugins: [tailwindcss(), svelte({ configFile: false })],
  resolve: { alias: { $lib: `${webui}src/lib` } },
  // The server's own images (the Allstarr mark, provider marks), which the dashboard gets from the server.
  publicDir: `${webui}../allstarr/wwwroot`,
  define: { __APP_VERSION__: JSON.stringify("gallery") },
  cacheDir: `${webui}node_modules/.vite-gallery`,
  build: { outDir: `${webui}test-results/gallery-build`, emptyOutDir: true },
  server: { port: 5180, fs: { allow: [webui] } },
  preview: { port: 5180 },
});

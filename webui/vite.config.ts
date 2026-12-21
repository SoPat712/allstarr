import { createReadStream, existsSync, readFileSync, statSync } from "node:fs";
import { extname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { sveltekit } from "@sveltejs/kit/vite";
import tailwindcss from "@tailwindcss/vite";
import { defineConfig, type Plugin } from "vite";

const versionSource = readFileSync(fileURLToPath(new URL("../allstarr/AppVersion.cs", import.meta.url)), "utf8");
const appVersion = versionSource.match(/Version = "([^"]+)"/)?.[1];

if (!appVersion) {
  throw new Error("Could not read the canonical Allstarr version.");
}

// The browser tests run against `vite preview` with no Allstarr server behind it, so the proxy below had nothing to
// reach for the server's own images and fonts. When the tests ask for it, preview serves them straight from the
// server's wwwroot folder, the same files the server would send, and answers 404 for anything that isn't there.
const testAssetRoot = fileURLToPath(new URL("../allstarr/wwwroot/", import.meta.url));
const testAssetTypes: Record<string, string> = {
  ".svg": "image/svg+xml",
  ".png": "image/png",
  ".ico": "image/x-icon",
  ".jpg": "image/jpeg",
  ".webp": "image/webp",
  ".woff2": "font/woff2",
};
function testAssets(): Plugin {
  return {
    name: "allstarr-test-assets",
    configurePreviewServer(server) {
      if (process.env.ALLSTARR_TEST_ASSETS !== "1") return;
      // Added before the proxy, so these paths never reach it.
      server.middlewares.use((request, response, next) => {
        let path: string;
        try {
          path = decodeURIComponent(new URL(request.url ?? "/", "http://preview").pathname);
        } catch {
          return next();
        }
        if (!/^\/(images|fonts)\//.test(path) && path !== "/favicon.svg") return next();
        const file = resolve(testAssetRoot, "." + path);
        const type = testAssetTypes[extname(file).toLowerCase()];
        if (!file.startsWith(testAssetRoot) || !type || !existsSync(file) || !statSync(file).isFile()) {
          response.statusCode = 404;
          return response.end();
        }
        response.setHeader("Content-Type", type);
        createReadStream(file).pipe(response);
      });
    },
  };
}

export default defineConfig({
  plugins: [tailwindcss(), sveltekit(), testAssets()],
  define: {
    __APP_VERSION__: JSON.stringify(appVersion),
  },
  server: {
    proxy: {
      "/api": "http://127.0.0.1:5275",
      "/fonts": "http://127.0.0.1:5275",
      "/images": "http://127.0.0.1:5275",
      "/favicon.svg": "http://127.0.0.1:5275",
      "/apple-touch-icon.png": "http://127.0.0.1:5275",
      "/manifest.webmanifest": "http://127.0.0.1:5275",
      "/icon-192.png": "http://127.0.0.1:5275",
      "/icon-512.png": "http://127.0.0.1:5275",
      "/icon-maskable-512.png": "http://127.0.0.1:5275",
    },
  },
});

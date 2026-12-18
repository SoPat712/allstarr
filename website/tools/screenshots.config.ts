import { fileURLToPath } from "node:url";
import { defineConfig } from "@playwright/test";

// Captures the website's dashboard pictures from a production build of the WebUI, with every API call answered by
// invented showcase data (see showcase-data.ts). Nothing reaches a real server.
const webui = fileURLToPath(new URL("../../webui/", import.meta.url));
const port = Number(process.env.ALLSTARR_SHOT_PORT ?? 4174);

export default defineConfig({
  testDir: ".",
  testMatch: "screenshots.spec.ts",
  fullyParallel: false,
  workers: 1,
  timeout: 180_000,
  expect: { timeout: 15_000 },
  reporter: "line",
  use: { baseURL: `http://127.0.0.1:${port}/`, browserName: "chromium", trace: "off" },
  webServer: {
    command: `${process.env.ALLSTARR_SHOT_SKIP_BUILD === "1" ? "" : "npm run build && "}npm run preview -- --host 127.0.0.1 --port ${port} --strictPort`,
    cwd: webui,
    url: `http://127.0.0.1:${port}/`,
    reuseExistingServer: false,
    timeout: 300_000,
  },
});

import { existsSync } from "node:fs";
import { defineConfig } from "@playwright/test";

const port = Number(process.env.ALLSTARR_TEST_PORT ?? 4173);
if (!Number.isInteger(port) || port < 1024 || port > 65535) throw new Error("Invalid browser test port.");
const preview = `npm run preview -- --host 127.0.0.1 --port ${port}`;
const webServerCommand =
  process.env.PLAYWRIGHT_SKIP_BUILD === "1" || existsSync("build/index.html") ? preview : `npm run build && ${preview}`;
const playwrightJsonOutput = process.env.PLAYWRIGHT_JSON_OUTPUT_FILE;
const reporter = playwrightJsonOutput
  ? [[process.env.CI ? "github" : "line"], ["json", { outputFile: playwrightJsonOutput }]]
  : process.env.CI
    ? "github"
    : "line";

export default defineConfig({
  testDir: "./tests",
  testMatch: "**/*.e2e.ts",
  testIgnore: process.env.UI_AUDIT ? [] : ["**/ui-audit.e2e.ts"],
  fullyParallel: true,
  timeout: 120_000,
  expect: {
    timeout: 15_000,
  },
  reporter,
  use: {
    baseURL: `http://127.0.0.1:${port}/`,
    trace: "retain-on-failure",
    // On a busy machine a side panel's slide-in can stand still for two frames, which Playwright takes for settled. The
    // button then moves away between press and release, and the click is lost without an error. A spec that checks
    // motion turns it back on with emulateMedia({ reducedMotion: "no-preference" }).
    contextOptions: { reducedMotion: "reduce" },
  },
  webServer: {
    command: webServerCommand,
    url: `http://127.0.0.1:${port}/`,
    reuseExistingServer: !process.env.CI,
    // Preview serves the server's own images and fonts, since no server runs behind its proxy (see vite.config.ts).
    env: { ALLSTARR_TEST_ASSETS: "1" },
  },
});

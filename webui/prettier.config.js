// Prettier owns layout for the WebUI. Run `npm run format` to apply it and `npm run format:check` to verify.
// 120 columns keeps dense Svelte markup and long Tailwind class lists readable without one attribute per line.
/** @type {import("prettier").Config} */
export default {
  printWidth: 120,
  tabWidth: 2,
  useTabs: false,
  semi: true,
  singleQuote: false,
  trailingComma: "all",
  arrowParens: "avoid",
  bracketSameLine: false,
  endOfLine: "lf",
  plugins: ["prettier-plugin-svelte", "prettier-plugin-tailwindcss"],
  tailwindStylesheet: "./src/app.css",
  tailwindFunctions: ["tv", "cn"],
  overrides: [{ files: "*.svelte", options: { parser: "svelte" } }],
};

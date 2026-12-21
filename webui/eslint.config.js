// ESLint checks correctness only: bugs, unhandled promises, Svelte reactivity and accessibility.
// Layout and wrapping belong to Prettier (prettier.config.js), so stylistic rules stay off.
import js from "@eslint/js";
import prettier from "eslint-config-prettier";
import svelte from "eslint-plugin-svelte";
import globals from "globals";
import ts from "typescript-eslint";
import { defineConfig } from "eslint/config";
import svelteConfig from "./svelte.config.js";

export default defineConfig(
  {
    ignores: [".svelte-kit/", "build/", "node_modules/", "test-results/", "playwright-report/"],
  },
  js.configs.recommended,
  ts.configs.recommended,
  svelte.configs.recommended,
  prettier,
  svelte.configs.prettier,
  {
    languageOptions: {
      globals: { ...globals.browser, ...globals.node },
      parserOptions: {
        projectService: true,
        tsconfigRootDir: import.meta.dirname,
      },
    },
  },
  {
    files: ["**/*.svelte", "**/*.svelte.ts", "**/*.svelte.js"],
    languageOptions: {
      parserOptions: {
        extraFileExtensions: [".svelte"],
        parser: ts.parser,
        svelteConfig,
      },
    },
  },
  {
    rules: {
      // Unused code hides mistakes. A leading underscore marks a deliberately unused binding.
      "@typescript-eslint/no-unused-vars": [
        "error",
        {
          args: "after-used",
          argsIgnorePattern: "^_",
          varsIgnorePattern: "^_",
          caughtErrors: "none",
          destructuredArrayIgnorePattern: "^_",
          ignoreRestSiblings: true,
        },
      ],
      // A promise nobody awaits loses its error. Await it, return it, or mark a deliberate fire-and-forget with void.
      "@typescript-eslint/no-floating-promises": "error",
      // Event attributes and timer callbacks may be async: Svelte and the browser ignore the returned promise, and
      // these bodies handle their own errors. Conditions and spreads are still checked.
      "@typescript-eslint/no-misused-promises": [
        "error",
        { checksVoidReturn: { attributes: false, arguments: false } },
      ],
      "@typescript-eslint/await-thenable": "error",
      "@typescript-eslint/no-for-in-array": "error",
      "@typescript-eslint/no-implied-eval": "error",
      "@typescript-eslint/only-throw-error": "error",
      "no-implied-eval": "off",
      // An empty catch is the deliberate way to ignore unavailable storage and similar optional browser APIs.
      "no-empty": ["error", { allowEmptyCatch: true }],
      // Text sanitizers match control characters on purpose.
      "no-control-regex": "off",
      // svelte-check (strict TypeScript) owns types; `any` is limited to lazily loaded components and test fixtures.
      "@typescript-eslint/no-explicit-any": "off",
      // {@html} bypasses escaping; any use needs a reviewed, sanitized source.
      "svelte/no-at-html-tags": "error",
      // Adding keys changes how Svelte reuses rows (focus, transitions, component state) and a duplicate key
      // throws at runtime, so keys are added where identity matters, not everywhere.
      "svelte/require-each-key": "off",
      // The app uses SvelteKit's hash router; links are `#/...` fragments and need no base path.
      "svelte/no-navigation-without-resolve": "off",
      // Plain Map, Set and Date values in components are deliberate non-reactive caches and builders;
      // making them reactive changes when effects run.
      "svelte/prefer-svelte-reactivity": "off",
      // `{" "}` and `{" · "}` keep spaces that Svelte would otherwise trim at block edges.
      "svelte/no-useless-mustaches": "off",
    },
  },
  {
    files: ["**/*.js", "**/*.mjs", "**/*.ts"],
    ignores: ["**/*.svelte.ts", "**/*.svelte.js"],
    rules: {
      // Destructuring may mix bindings that are reassigned with ones that aren't. (Svelte files use svelte/prefer-const.)
      "prefer-const": ["error", { destructuring: "all" }],
    },
  },
  {
    files: ["**/*.ts", "**/*.svelte"],
    rules: {
      // TypeScript reports undefined names, including ambient globals such as __APP_VERSION__.
      "no-undef": "off",
    },
  },
  {
    files: ["**/*.svelte", "**/*.svelte.ts"],
    rules: {
      // A bare read inside $effect is how a component subscribes to a value it doesn't otherwise use.
      "@typescript-eslint/no-unused-expressions": "off",
    },
  },
  {
    // Pages are built from the shared pieces in lib/components/patterns, so a fix to a dialog, menu, table or fold
    // reaches every page. The pieces themselves (and the primitives under ui/) are where the raw elements live.
    files: ["src/**/*.svelte"],
    ignores: ["src/lib/components/patterns/**", "src/lib/components/ui/**", "src/lib/components/ConfirmDialog.svelte"],
    rules: {
      "svelte/no-restricted-html-elements": [
        "error",
        { elements: ["table"], message: "Use DataTable (lib/components/patterns) for tables." },
        { elements: ["details"], message: "Use AdvancedFold (lib/components/patterns) for folds." },
        { elements: ["dialog"], message: "Use AppDialog or ConfirmDialog for dialogs." },
        { elements: ["select"], message: "Use SelectField for dropdowns." },
        {
          elements: ["dl", "dt", "dd"],
          message: "Use Facts and Fact (lib/components/patterns) for label and value lists.",
        },
      ],
      "no-restricted-syntax": [
        "error",
        {
          selector: "SvelteElement[name.object.name='Dialog'][name.property.name=/^(Root|Content)$/]",
          message: "Use AppDialog (lib/components/patterns) instead of building a dialog from the primitive.",
        },
        {
          selector: "SvelteElement[name.object.name='AlertDialog'][name.property.name=/^(Root|Content)$/]",
          message: "Use ConfirmDialog for confirmations.",
        },
        {
          selector: "SvelteElement[name.object.name='DropdownMenu'][name.property.name='Root']",
          message: "Use OverflowMenu (lib/components/patterns) for action menus.",
        },
        {
          selector: "SvelteElement[name.name='input'] SvelteAttribute[key.name='type'] > SvelteLiteral[value='radio']",
          message:
            "Use ChoiceGroup (lib/components/patterns) for radio choices, or ScopeChoice for a personal-or-household choice.",
        },
      ],
    },
  },
  {
    // Copying goes through CopyButton or copyText (lib/components/patterns/clipboard.ts), which fall back to the copy
    // command where the Clipboard API is missing (a dashboard opened over plain HTTP) and tell the person what happened.
    files: ["src/**/*.svelte", "src/**/*.ts"],
    ignores: ["src/lib/components/patterns/**"],
    rules: {
      "no-restricted-properties": [
        "error",
        {
          object: "navigator",
          property: "clipboard",
          message: "Use CopyButton, or copyText from lib/components/patterns/clipboard.ts.",
        },
      ],
    },
  },
  {
    files: ["tests/**"],
    rules: {
      // Browser init scripts capture `this` for callbacks defined inside fake classes.
      "@typescript-eslint/no-this-alias": "off",
    },
  },
  {
    // Build and tool configuration outside the SvelteKit project: no type information.
    files: ["*.js", "*.mjs", "*.ts", "scripts/**"],
    extends: [ts.configs.disableTypeChecked],
  },
);

import { expect, it } from "vitest";
import { viewProps } from "./pages";

it("reads only what a page uses, so its view doesn't start over when something else changes", () => {
  const read: string[] = [];
  const state = new Proxy({} as Parameters<typeof viewProps>[1], {
    get(_, name) {
      read.push(String(name));
      return name === "query" ? new URLSearchParams() : null;
    },
  });
  viewProps("/", state);
  expect(read).toEqual(["administrator"]);
});

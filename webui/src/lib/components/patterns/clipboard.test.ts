import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { copyText } from "./clipboard";

// A stand-in for the few document pieces the copy command uses; the unit tests run without a browser.
function fakeDocument(commandWorks: boolean) {
  const field = {
    value: "",
    readOnly: false,
    tabIndex: 0,
    style: { cssText: "" },
    setAttribute: vi.fn(),
    select: vi.fn(),
    remove: vi.fn(),
  };
  const body = { appendChild: vi.fn() };
  const document = {
    activeElement: null,
    body,
    createElement: vi.fn(() => field),
    execCommand: vi.fn(() => commandWorks),
  };
  return { document, field, body };
}

describe("copyText", () => {
  beforeEach(() => vi.stubGlobal("HTMLElement", class {}));
  afterEach(() => vi.unstubAllGlobals());

  it("uses the Clipboard API when the browser offers it", async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    vi.stubGlobal("navigator", { clipboard: { writeText } });
    const { document } = fakeDocument(true);
    vi.stubGlobal("document", document);
    expect(await copyText("https://music.example.com")).toBe(true);
    expect(writeText).toHaveBeenCalledWith("https://music.example.com");
    expect(document.execCommand).not.toHaveBeenCalled();
  });

  it("falls back to the copy command over plain HTTP, from a hidden field holding exactly the text", async () => {
    vi.stubGlobal("navigator", {});
    const { document, field, body } = fakeDocument(true);
    vi.stubGlobal("document", document);
    expect(await copyText("http://192.0.2.10:5274")).toBe(true);
    expect(field.value).toBe("http://192.0.2.10:5274");
    expect(body.appendChild).toHaveBeenCalledWith(field);
    expect(field.select).toHaveBeenCalled();
    expect(document.execCommand).toHaveBeenCalledWith("copy");
    expect(field.remove).toHaveBeenCalled();
  });

  it("tries the copy command when the browser refuses the Clipboard API", async () => {
    vi.stubGlobal("navigator", { clipboard: { writeText: vi.fn().mockRejectedValue(new Error("denied")) } });
    const { document } = fakeDocument(true);
    vi.stubGlobal("document", document);
    expect(await copyText("listener")).toBe(true);
    expect(document.execCommand).toHaveBeenCalledWith("copy");
  });

  it("says nothing was copied when both are refused, and cleans up the hidden field", async () => {
    vi.stubGlobal("navigator", {});
    const { document, field } = fakeDocument(false);
    vi.stubGlobal("document", document);
    expect(await copyText("listener")).toBe(false);
    expect(field.remove).toHaveBeenCalled();
  });

  it("puts the hidden field inside the given dialog so its focus trap allows the selection", async () => {
    vi.stubGlobal("navigator", {});
    const { document, field, body } = fakeDocument(true);
    vi.stubGlobal("document", document);
    const dialog = { appendChild: vi.fn() };
    await copyText("diagnostics", { within: dialog as unknown as Element });
    expect(dialog.appendChild).toHaveBeenCalledWith(field);
    expect(body.appendChild).not.toHaveBeenCalled();
  });
});

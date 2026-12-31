import { afterEach, expect, it, vi } from "vitest";
import { afterTyping } from "./after-typing";

afterEach(() => vi.useRealTimers());

it("asks once typing pauses and takes back a question that was replaced", async () => {
  vi.useFakeTimers();
  const ask = vi.fn(async (signal: AbortSignal) => void signal);
  afterTyping(ask)();
  const stop = afterTyping(ask);
  await vi.advanceTimersByTimeAsync(299);
  expect(ask).not.toHaveBeenCalled();
  await vi.advanceTimersByTimeAsync(1);
  expect(ask).toHaveBeenCalledOnce();
  const signal = ask.mock.calls[0][0];
  expect(signal.aborted).toBe(false);
  stop();
  expect(signal.aborted).toBe(true);
});

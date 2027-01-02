import { afterEach, describe, expect, it, vi } from "vitest";
import { acceptUpdate, createManualRefresh, createRefreshScheduler, liveUpdates } from "./live-updates.svelte";

afterEach(() => {
  liveUpdates.close();
  vi.useRealTimers();
});

describe("acceptUpdate", () => {
  it("deduplicates event IDs without comparing unrelated resource revisions", () => {
    const revisions = new Map<string, number>();
    const eventIds = new Set<string>();

    expect(acceptUpdate({ resource: "job", resourceId: "job-1", revision: 5 }, "event-1", revisions, eventIds)).toBe(
      true,
    );
    expect(
      acceptUpdate({ resource: "track-match", resourceId: "match-1", revision: 1 }, "event-2", revisions, eventIds),
    ).toBe(true);
    expect(acceptUpdate({ resource: "job", resourceId: "job-1", revision: 4 }, "event-3", revisions, eventIds)).toBe(
      false,
    );
    expect(acceptUpdate({ resource: "job", resourceId: "job-1", revision: 5 }, "event-1", revisions, eventIds)).toBe(
      false,
    );
  });

  it("checks for changes even while the unified stream is available", () => {
    vi.useFakeTimers();
    const listener = vi.fn();
    const unsubscribe = liveUpdates.subscribe(listener, 1_000);

    liveUpdates.state.status = "reconnecting";
    vi.advanceTimersByTime(1_000);
    expect(listener).toHaveBeenCalledOnce();

    liveUpdates.state.status = "live";
    vi.advanceTimersByTime(1_000);
    expect(listener).toHaveBeenCalledTimes(2);

    unsubscribe();
    liveUpdates.state.status = "stale";
    vi.advanceTimersByTime(1_000);
    expect(listener).toHaveBeenCalledTimes(2);
  });

  it("coalesces refreshes and cancels pending work", () => {
    vi.useFakeTimers();
    const refresh = vi.fn();
    const scheduler = createRefreshScheduler(refresh, 250);

    scheduler.schedule();
    scheduler.schedule();
    vi.advanceTimersByTime(250);
    expect(refresh).toHaveBeenCalledOnce();

    scheduler.schedule();
    scheduler.cancel();
    vi.advanceTimersByTime(250);
    expect(refresh).toHaveBeenCalledOnce();
  });

  it("waits for a slow answer, then asks once more for what changed meanwhile", async () => {
    vi.useFakeTimers();
    const answers: Array<() => void> = [];
    const refresh = vi.fn(() => new Promise<void>(resolve => answers.push(resolve)));
    const scheduler = createRefreshScheduler(refresh);
    scheduler.schedule();
    await vi.advanceTimersByTimeAsync(250);
    for (let change = 0; change < 5; change++) {
      scheduler.schedule();
      await vi.advanceTimersByTimeAsync(1_000);
    }
    expect(refresh).toHaveBeenCalledOnce();
    answers[0]();
    await vi.advanceTimersByTimeAsync(250);
    expect(refresh).toHaveBeenCalledTimes(2);
    answers[1]();
    await vi.advanceTimersByTimeAsync(5_000);
    expect(refresh).toHaveBeenCalledTimes(2);
  });
});

it("refreshes subscribers after reconnect and ignores malformed stream messages", () => {
  const handlers = new Map<string, (event: { data: string }) => void>();
  let fail: (() => void) | undefined;
  class Stream {
    set onerror(value: () => void) {
      fail = value;
    }
    addEventListener(name: string, listener: (event: { data: string }) => void) {
      handlers.set(name, listener);
    }
    close() {}
  }
  vi.stubGlobal("EventSource", Stream);
  const listener = vi.fn();
  const unsubscribe = liveUpdates.subscribe(listener);
  liveUpdates.connect();
  handlers.get("stream-status")?.({ data: "{}" });
  expect(listener).toHaveBeenCalledOnce();
  fail?.();
  handlers.get("stream-status")?.({ data: "{}" });
  expect(listener).toHaveBeenCalledTimes(2);
  expect(() => handlers.get("update")?.({ data: "invalid-json" })).not.toThrow();
  unsubscribe();
  liveUpdates.close();
  vi.unstubAllGlobals();
});

it("opens the stream again after an error answer", () => {
  vi.useFakeTimers();
  const streams: Stream[] = [];
  class Stream {
    readyState = 0;
    onerror?: () => void;
    constructor() {
      streams.push(this);
    }
    addEventListener() {}
    close() {}
  }
  vi.stubGlobal("EventSource", Stream);
  liveUpdates.connect(true, "everyone");
  streams[0].onerror?.();
  vi.advanceTimersByTime(60_000);
  expect(streams).toHaveLength(1);

  streams[0].readyState = 2;
  streams[0].onerror?.();
  vi.advanceTimersByTime(5_000);
  expect(streams).toHaveLength(2);
  expect(liveUpdates.state.status).toBe("stale");

  streams[1].readyState = 2;
  streams[1].onerror?.();
  liveUpdates.close();
  vi.advanceTimersByTime(60_000);
  expect(streams).toHaveLength(2);
  vi.unstubAllGlobals();
});

it("reconnects with a fresh cursor when administrators change scope", () => {
  const opened: string[] = [];
  const closed = vi.fn();
  class Stream {
    constructor(url: string) {
      opened.push(url);
    }
    addEventListener() {}
    close() {
      closed();
    }
  }
  vi.stubGlobal("EventSource", Stream);
  liveUpdates.connect(true, "mine");
  liveUpdates.setScope("everyone");
  expect(opened).toEqual(["/api/admin/updates/stream?scope=mine", "/api/admin/updates/stream?scope=everyone"]);
  expect(closed).toHaveBeenCalledOnce();
  liveUpdates.setScope("everyone");
  expect(opened).toHaveLength(2);
  liveUpdates.close();
  liveUpdates.connect(false, "everyone");
  liveUpdates.setScope("everyone");
  expect(opened.at(-1)).toBe("/api/admin/updates/stream?scope=mine");
  expect(opened).toHaveLength(3);
  liveUpdates.close();
  vi.unstubAllGlobals();
});

it("ignores queued messages from the previous household stream after switching to Mine", () => {
  const streams: Array<Map<string, (event: { data: string; lastEventId?: string }) => void>> = [];
  class Stream {
    handlers = new Map<string, (event: { data: string; lastEventId?: string }) => void>();
    constructor() {
      streams.push(this.handlers);
    }
    addEventListener(name: string, callback: (event: { data: string }) => void) {
      this.handlers.set(name, callback);
    }
    close() {}
  }
  vi.stubGlobal("EventSource", Stream);
  const received = vi.fn();
  const unsubscribe = liveUpdates.subscribe(received);
  liveUpdates.connect(true, "everyone");
  liveUpdates.setScope("mine");
  streams[0].get("update")?.({ data: '{"resource":"job","resourceId":"other"}', lastEventId: "old-event" });
  expect(received).not.toHaveBeenCalled();
  streams[1].get("update")?.({ data: '{"resource":"job","resourceId":"own"}', lastEventId: "new-event" });
  expect(received).toHaveBeenCalledOnce();
  unsubscribe();
  liveUpdates.close();
  vi.unstubAllGlobals();
});

it("refreshes on focus and visibility, pauses hidden polling, and removes listeners", () => {
  vi.useFakeTimers();
  const surface = new EventTarget();
  const doc = new EventTarget() as EventTarget & { visibilityState: string };
  doc.visibilityState = "visible";
  vi.stubGlobal("window", surface);
  vi.stubGlobal("document", doc);
  const receive = vi.fn();
  const unsubscribe = liveUpdates.subscribe(receive, 1000);
  doc.visibilityState = "hidden";
  vi.advanceTimersByTime(1000);
  expect(receive).not.toHaveBeenCalled();
  surface.dispatchEvent(new Event("focus"));
  expect(receive).not.toHaveBeenCalled();
  doc.visibilityState = "visible";
  doc.dispatchEvent(new Event("visibilitychange"));
  surface.dispatchEvent(new Event("focus"));
  expect(receive).toHaveBeenCalledTimes(2);
  unsubscribe();
  surface.dispatchEvent(new Event("focus"));
  vi.advanceTimersByTime(1000);
  expect(receive).toHaveBeenCalledTimes(2);
  vi.unstubAllGlobals();
});

it("shows manual progress only for explicitly requested work and clears it on failure", async () => {
  const manual = createManualRefresh();
  let finish!: () => void;
  const work = new Promise<void>(resolve => {
    finish = resolve;
  });
  expect(manual.pending).toBe(false);
  const running = manual.run(() => work);
  expect(manual.pending).toBe(true);
  const duplicate = vi.fn();
  await manual.run(duplicate);
  expect(duplicate).not.toHaveBeenCalled();
  finish();
  await running;
  expect(manual.pending).toBe(false);
  await expect(
    manual.run(async () => {
      throw new Error("offline");
    }),
  ).rejects.toThrow("offline");
  expect(manual.pending).toBe(false);
});

it("throttles mix updates to thirty seconds, pauses hidden work, and never overlaps", async () => {
  vi.useFakeTimers();
  const doc = { visibilityState: "visible" };
  vi.stubGlobal("document", doc);
  let finish!: () => void;
  const refresh = vi.fn(
    () =>
      new Promise<void>(resolve => {
        finish = resolve;
      }),
  );
  const scheduler = createRefreshScheduler(refresh, 250, 30_000);
  scheduler.schedule();
  scheduler.schedule();
  await vi.advanceTimersByTimeAsync(250);
  expect(refresh).toHaveBeenCalledOnce();
  scheduler.schedule();
  await vi.advanceTimersByTimeAsync(35_000);
  expect(refresh).toHaveBeenCalledOnce();
  finish();
  await Promise.resolve();
  doc.visibilityState = "hidden";
  scheduler.schedule();
  await vi.advanceTimersByTimeAsync(30_000);
  expect(refresh).toHaveBeenCalledOnce();
  doc.visibilityState = "visible";
  scheduler.schedule();
  doc.visibilityState = "hidden";
  await vi.advanceTimersByTimeAsync(250);
  expect(refresh).toHaveBeenCalledOnce();
  doc.visibilityState = "visible";
  scheduler.schedule();
  await vi.advanceTimersByTimeAsync(250);
  expect(refresh).toHaveBeenCalledTimes(2);
  finish();
  await Promise.resolve();
  scheduler.schedule();
  await vi.advanceTimersByTimeAsync(29_999);
  expect(refresh).toHaveBeenCalledTimes(2);
  await vi.advanceTimersByTimeAsync(1);
  expect(refresh).toHaveBeenCalledTimes(3);
  finish();
  await Promise.resolve();
  scheduler.schedule();
  scheduler.cancel();
  await vi.advanceTimersByTimeAsync(30_000);
  expect(refresh).toHaveBeenCalledTimes(3);
  vi.unstubAllGlobals();
});

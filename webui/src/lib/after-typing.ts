/**
 * Asks once typing pauses. The function it returns takes the question back, so a search nobody waits for any more doesn't
 * keep a service busy, and its late answer can be told by the signal.
 */
export function afterTyping(ask: (signal: AbortSignal) => Promise<void>, pause = 300) {
  const asking = new AbortController();
  const timer = setTimeout(() => void ask(asking.signal), pause);
  return () => {
    clearTimeout(timer);
    asking.abort();
  };
}

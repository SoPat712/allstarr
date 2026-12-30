/** Saves the latest value of each key once it hasn't changed for `delay` ms, one save at a time. */
export function createDelayedSave<K, V>(delay: number, save: (key: K, value: V) => Promise<void>) {
  const pending = new Map<K, { value: V; due: number }>();
  const waiting: Array<() => void> = [];
  let timer: ReturnType<typeof setTimeout> | undefined;
  let active = false;

  function schedule() {
    clearTimeout(timer);
    if (active) return;
    if (!pending.size) {
      for (const resolve of waiting.splice(0)) resolve();
      return;
    }
    const wait = Math.min(...[...pending.values()].map(item => item.due)) - Date.now();
    if (wait <= 0) void write();
    else timer = setTimeout(() => void write(), wait);
  }

  async function write() {
    if (active) return;
    const next = [...pending].find(([, item]) => item.due <= Date.now());
    if (!next) {
      schedule();
      return;
    }
    const [key, item] = next;
    pending.delete(key);
    active = true;
    try {
      await save(key, item.value);
    } finally {
      active = false;
      schedule();
    }
  }

  return {
    pending: (key: K) => pending.get(key)?.value,
    change(key: K, value: V) {
      pending.set(key, { value, due: Date.now() + delay });
      schedule();
    },
    discard(key: K) {
      pending.delete(key);
      schedule();
    },
    /** Saves what is waiting now; done when nothing is left. */
    flush() {
      for (const item of pending.values()) item.due = 0;
      clearTimeout(timer);
      void write();
      return active || pending.size ? new Promise<void>(resolve => waiting.push(resolve)) : Promise.resolve();
    },
  };
}

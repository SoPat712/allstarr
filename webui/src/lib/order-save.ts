import { createDelayedSave } from "./delayed-save";

export function createOrderSave(options: {
  save: (id: string, order: string[]) => Promise<void>;
  saved: (id: string, order: string[], previous: string[]) => void;
  failed: (id: string, cause: unknown) => void | Promise<void>;
}) {
  const saves = createDelayedSave<string, { order: string[]; previous: string[] }>(800, async (id, item) => {
    try {
      await options.save(id, item.order);
      const queued = saves.pending(id);
      if (queued) queued.previous = item.order;
      options.saved(id, item.order, item.previous);
    } catch (cause) {
      saves.discard(id);
      await options.failed(id, cause);
    }
  });

  return {
    change(id: string, order: string[], previous: string[]) {
      saves.change(id, { order: [...order], previous: saves.pending(id)?.previous ?? [...previous] });
    },
    flush: saves.flush,
  };
}

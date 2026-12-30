import { createDelayedSave } from "./delayed-save";

export type ProfileScope = "me" | "household";

export function createProfileSave<T>(options: {
  save: (scope: ProfileScope, value: T) => Promise<unknown>;
  saved: (scope: ProfileScope, value: T) => void;
  failed: (scope: ProfileScope, cause: unknown) => void;
}) {
  return createDelayedSave<ProfileScope, T>(500, async (scope, value) => {
    try {
      await options.save(scope, value);
      options.saved(scope, value);
    } catch (cause) {
      options.failed(scope, cause);
    }
  });
}

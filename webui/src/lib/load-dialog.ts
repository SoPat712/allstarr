import { toast } from "./toasts";

/** Loads a dialog's code the first time it opens. When that fails, `close` undoes the opening and a toast says so. */
export function loadDialog<T>(
  code: Promise<{ default: T }>,
  loaded: (dialog: T) => void,
  close: () => void,
  failure: string,
) {
  code
    .then(module => loaded(module.default))
    .catch(() => {
      close();
      toast.error(failure);
    });
}

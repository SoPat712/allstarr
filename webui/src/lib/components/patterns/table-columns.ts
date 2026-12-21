// Resizing DataTable columns: dragging or pressing the arrow keys on a column's edge, and giving the table its own
// widths back. DataTable loads this only when someone first touches a column edge, so pages with tables don't carry it.
export type ColumnWidths = Record<string, number>;

export type ResizableTable = {
  label: string;
  keys: string[];
  cells: (HTMLElement | undefined)[];
  widths: () => ColumnWidths;
  setWidths: (widths: ColumnWidths) => void;
  setResizing: (key: string | null) => void;
};

export const minimumColumn = 48;
const step = 16;

export function saveWidths(label: string, widths: ColumnWidths) {
  try {
    const key = `allstarr.table-columns.${label}`;
    if (Object.keys(widths).length) localStorage.setItem(key, JSON.stringify(widths));
    else localStorage.removeItem(key);
  } catch {
    // A browser that keeps nothing still resizes for this visit.
  }
}

// Before the first change, every shown column keeps the width it has now, so nothing else moves.
function settle(table: ResizableTable) {
  if (Object.keys(table.widths()).length) return;
  table.setWidths(
    Object.fromEntries(
      table.keys
        .map((key, index) => [key, Math.round(table.cells[index]?.getBoundingClientRect().width ?? 0)] as const)
        .filter(([, width]) => width > 0),
    ),
  );
}

function setWidth(table: ResizableTable, key: string, width: number) {
  table.setWidths({ ...table.widths(), [key]: Math.max(minimumColumn, Math.round(width)) });
}

export function startResize(table: ResizableTable, index: number, handle: HTMLElement, pointerId: number, x: number) {
  settle(table);
  const key = table.keys[index];
  const start = table.widths()[key] ?? table.cells[index]?.getBoundingClientRect().width ?? minimumColumn;
  table.setResizing(key);
  try {
    handle.setPointerCapture(pointerId);
  } catch {
    // The pointer was already released; the move listeners below still end cleanly on the next up.
  }
  const move = (next: PointerEvent) => setWidth(table, key, start + next.clientX - x);
  const stop = () => {
    handle.removeEventListener("pointermove", move);
    handle.removeEventListener("pointerup", stop);
    handle.removeEventListener("pointercancel", stop);
    table.setResizing(null);
    saveWidths(table.label, table.widths());
  };
  handle.addEventListener("pointermove", move);
  handle.addEventListener("pointerup", stop);
  handle.addEventListener("pointercancel", stop);
}

export function resizeWithKey(table: ResizableTable, index: number, key: string, wide: boolean) {
  if (key === "Escape") return resetWidths(table);
  settle(table);
  const column = table.keys[index];
  setWidth(
    table,
    column,
    (table.widths()[column] ?? minimumColumn) + (key === "ArrowRight" ? 1 : -1) * (wide ? step * 4 : step),
  );
  saveWidths(table.label, table.widths());
}

export function resetWidths(table: ResizableTable) {
  table.setWidths({});
  saveWidths(table.label, {});
}

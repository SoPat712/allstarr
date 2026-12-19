/** How far an edge fades, in pixels; app.css uses the same 1.5rem. */
export const EDGE_FADE = 24;

/**
 * Marks a row that scrolls sideways with data-edge-start and data-edge-end while more items sit past that edge,
 * so app.css can fade the edge and show there's more. The fade follows the scroll position and never moves by itself.
 */
export function scrollEdges(node: HTMLElement) {
  let frame = 0;
  const update = () => {
    frame = 0;
    const room = node.scrollWidth - node.clientWidth;
    const left = Math.abs(node.scrollLeft);
    node.toggleAttribute("data-edge-start", room > 1 && left > 1);
    node.toggleAttribute("data-edge-end", room > 1 && left < room - 1);
  };
  const schedule = () => {
    if (!frame) frame = requestAnimationFrame(update);
  };
  node.setAttribute("data-scroll-edges", "");
  update();
  node.addEventListener("scroll", update, { passive: true });
  const resize = typeof ResizeObserver === "undefined" ? null : new ResizeObserver(schedule);
  resize?.observe(node);
  // Tabs that appear later or counts that change alter the scroll width without resizing the row.
  const changes = new MutationObserver(schedule);
  changes.observe(node, { childList: true, subtree: true, characterData: true });
  return {
    destroy() {
      if (frame) cancelAnimationFrame(frame);
      node.removeEventListener("scroll", update);
      resize?.disconnect();
      changes.disconnect();
    },
  };
}

/** The part of a scrolling row that isn't faded, so a focused or selected item can be kept fully inside it. */
export function unfadedBounds(node: HTMLElement) {
  const bounds = node.getBoundingClientRect();
  const inset = node.scrollWidth > node.clientWidth + 1 ? EDGE_FADE : 0;
  return { left: bounds.left + inset, right: bounds.right - inset, width: bounds.width - 2 * inset };
}

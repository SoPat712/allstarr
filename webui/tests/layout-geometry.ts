import { expect, type Page } from "@playwright/test";

/**
 * Text and controls that escape their box at any width: the check behind the layout walk.
 *
 * It measures what a person sees, in one pass over the page:
 * - **escape**: text (its glyph boxes) or a control reaches past a surface it sits on (an ancestor that paints a
 *   background, border or shadow), after clipping by every `overflow` ancestor between them, so a cut-off line or a
 *   scroller's hidden part never counts;
 * - **overlap**: text runs into a button, link, field or other text of the same layer (a dialog, a side panel and the
 *   page are separate layers);
 * - **under a strip**: page text or a control lies under a fixed full-height strip such as the sidebar or a docked side
 *   panel;
 * - **viewport**: page text or a control reaches past the window's left or right edge outside a scroller.
 *
 * Hidden things never count: `display: none`, `visibility: hidden`, near-zero opacity, `clip`, screen-reader-only text
 * and anything clipped away. Wait for motion to end first; {@link expectNoEscapedText} does.
 */
export type LayoutAllowance = { selector: string; check?: "escape" | "overlap" | "strip" | "viewport"; reason: string };

// Each exception names the element, the check it is exempt from and why the overlap is intended.
export const layoutAllowances: LayoutAllowance[] = [];

async function settle(page: Page) {
  // Poll in real time: a page may run a fake clock that never fires animation frames.
  await expect
    .poll(
      () =>
        page.evaluate(
          () =>
            !document
              .getAnimations()
              .some(
                animation =>
                  animation.playState === "running" &&
                  animation.timeline === document.timeline &&
                  animation.effect?.getTiming().iterations !== Infinity,
              ),
        ),
      { timeout: 3_000 },
    )
    .toBe(true)
    .catch(() => {});
  await page.evaluate(() => document.fonts?.ready.then(() => undefined));
}

/** Every visible escape on the page, or inside `scope` (a CSS selector), as readable lines. */
export async function findEscapedText(page: Page, scope?: string, allowances = layoutAllowances) {
  await settle(page);
  return page.evaluate(
    ({ scope, allowances }) => {
      type Box = { left: number; top: number; right: number; bottom: number };
      const infinite: Box = { left: -Infinity, top: -Infinity, right: Infinity, bottom: Infinity };
      const intersect = (a: Box, b: Box): Box => ({
        left: Math.max(a.left, b.left),
        top: Math.max(a.top, b.top),
        right: Math.min(a.right, b.right),
        bottom: Math.min(a.bottom, b.bottom),
      });
      const width = (box: Box) => box.right - box.left,
        height = (box: Box) => box.bottom - box.top;
      const box = (rect: DOMRect): Box => ({ left: rect.left, top: rect.top, right: rect.right, bottom: rect.bottom });
      const round = (box: Box) =>
        `${Math.round(width(box))}×${Math.round(height(box))} at ${Math.round(box.left)},${Math.round(box.top)}`;

      const styles = new Map<Element, CSSStyleDeclaration>();
      const css = (element: Element) => {
        let style = styles.get(element);
        if (!style) styles.set(element, (style = getComputedStyle(element)));
        return style;
      };
      const transparent = (color: string) => color === "transparent" || /rgba\(.*,\s*0\)$/.test(color);

      // Opacity multiplies down the tree; a near-transparent ancestor hides its whole subtree.
      const hiddenMemo = new Map<Element, boolean>();
      const hidden = (element: Element): boolean => {
        const known = hiddenMemo.get(element);
        if (known !== undefined) return known;
        const style = css(element);
        const result =
          style.display === "none" ||
          style.visibility !== "visible" ||
          Number.parseFloat(style.opacity) < 0.05 ||
          (style.clip !== "auto" && style.clip !== "") ||
          style.contentVisibility === "hidden" ||
          // The body of a closed <details> is laid out but not shown.
          (element.tagName !== "SUMMARY" && element.parentElement?.matches("details:not([open])") === true) ||
          (element.parentElement ? hidden(element.parentElement) : false);
        hiddenMemo.set(element, result);
        return result;
      };

      const establishesContainingBlock = (element: Element, fixed: boolean) => {
        const style = css(element);
        return (
          (!fixed && style.position !== "static") ||
          style.transform !== "none" ||
          style.filter !== "none" ||
          /paint|layout|strict|content/.test(style.contain) ||
          /transform/.test(style.willChange)
        );
      };
      // The ancestor whose overflow clips this element: its parent in flow, its containing block when positioned.
      const clippingParent = (element: Element): Element | null => {
        const position = css(element).position;
        if (position !== "absolute" && position !== "fixed") return element.parentElement;
        let parent = element.parentElement;
        while (
          parent &&
          parent !== document.documentElement &&
          !establishesContainingBlock(parent, position === "fixed")
        )
          parent = parent.parentElement;
        return parent === document.documentElement && position === "fixed" ? null : parent;
      };
      const clipsX = (style: CSSStyleDeclaration) => style.overflowX !== "visible",
        clipsY = (style: CSSStyleDeclaration) => style.overflowY !== "visible";
      const paddingBox = (element: Element): Box => {
        const rect = element.getBoundingClientRect(),
          style = css(element);
        return {
          left: rect.left + Number.parseFloat(style.borderLeftWidth),
          top: rect.top + Number.parseFloat(style.borderTopWidth),
          right: rect.right - Number.parseFloat(style.borderRightWidth),
          bottom: rect.bottom - Number.parseFloat(style.borderBottomWidth),
        };
      };
      // Where this element's own box can be seen, and where its children can be seen.
      const visibleMemo = new Map<Element, Box>(),
        childMemo = new Map<Element, Box>();
      const visibleArea = (element: Element): Box => {
        let known = visibleMemo.get(element);
        if (known) return known;
        const parent = clippingParent(element);
        known = parent && parent !== document.documentElement ? childArea(parent) : infinite;
        visibleMemo.set(element, known);
        return known;
      };
      const childArea = (element: Element): Box => {
        let known = childMemo.get(element);
        if (known) return known;
        known = visibleArea(element);
        const style = css(element);
        if (clipsX(style) || clipsY(style) || style.clipPath !== "none" || /paint|strict|content/.test(style.contain)) {
          const own = paddingBox(element),
            paints = style.clipPath !== "none" || /paint|strict|content/.test(style.contain);
          known = intersect(known, {
            left: clipsX(style) || paints ? own.left : -Infinity,
            right: clipsX(style) || paints ? own.right : Infinity,
            top: clipsY(style) || paints ? own.top : -Infinity,
            bottom: clipsY(style) || paints ? own.bottom : Infinity,
          });
        }
        childMemo.set(element, known);
        return known;
      };

      // A layer is what paints on top of the page: a fixed element (dialog, side panel, menu, sidebar) or the top layer.
      const layerMemo = new Map<Element, Element>();
      const layer = (element: Element): Element => {
        const known = layerMemo.get(element);
        if (known) return known;
        const style = css(element);
        const result =
          style.position === "fixed" || element.matches("dialog[open], :popover-open")
            ? element
            : element.parentElement
              ? layer(element.parentElement)
              : document.documentElement;
        layerMemo.set(element, result);
        return result;
      };
      // A box that paints: a background, a border or a shadow. A thin rule (a chart grid line, a divider) is a line,
      // not a box, so labels set on it don't count as escaping it.
      const surface = (element: Element) => {
        if (element === document.body || element === document.documentElement) return false;
        const style = css(element);
        if (style.display === "contents") return false;
        const rect = element.getBoundingClientRect();
        if (rect.width <= 3 || rect.height <= 3) return false;
        if (!transparent(style.backgroundColor) || style.backgroundImage !== "none" || style.boxShadow !== "none")
          return true;
        return (["Top", "Right", "Bottom", "Left"] as const).some(
          side =>
            Number.parseFloat(style[`border${side}Width`]) > 0 &&
            style[`border${side}Style`] !== "none" &&
            !transparent(style[`border${side}Color`]),
        );
      };

      const describe = (element: Element) => {
        const parts: string[] = [];
        for (let current: Element | null = element; current && current !== document.body && parts.length < 4;) {
          const classes = [...current.classList].filter(name => !/^svelte-/.test(name)).slice(0, 2);
          const role = current.getAttribute("role");
          parts.unshift(
            `${current.tagName.toLowerCase()}${current.id && !/^(bits-|svelte-)/.test(current.id) ? `#${current.id}` : ""}${classes.map(name => `.${name}`).join("")}${role ? `[role=${role}]` : ""}`,
          );
          current = current.parentElement;
        }
        const text = (element.textContent ?? "").replace(/\s+/g, " ").trim();
        const name = text || element.getAttribute("aria-label") || "";
        return `${parts.join(" > ")}${name ? ` “${name.length > 48 ? `${name.slice(0, 47)}…` : name}”` : ""}`;
      };
      const allowed = (element: Element, check: string) =>
        allowances.some(item => (!item.check || item.check === check) && element.closest(item.selector));

      const scopes = scope ? [...document.querySelectorAll(scope)] : [document.body];
      const inScope = (element: Element) => scopes.some(root => root.contains(element));
      const controlSelector =
        "button, a[href], input:not([type=hidden]), select, textarea, summary, [role=button], [role=tab], [role=switch], [role=checkbox], [role=radio], [role=combobox], [role=slider], [data-slot=button]";

      type Item = { owner: Element; rects: Box[]; control: boolean; layer: Element; extent: Box };
      const items: Item[] = [];
      const add = (owner: Element, rects: Box[], control: boolean) => {
        const area = control ? visibleArea(owner) : childArea(owner);
        const clipped = rects
          .map(rect => intersect(rect, area))
          .filter(rect => width(rect) > 1.5 && height(rect) > 1.5);
        if (!clipped.length) return;
        items.push({
          owner,
          rects: clipped,
          control,
          layer: layer(owner),
          extent: clipped.reduce((all, rect) => ({
            left: Math.min(all.left, rect.left),
            top: Math.min(all.top, rect.top),
            right: Math.max(all.right, rect.right),
            bottom: Math.max(all.bottom, rect.bottom),
          })),
        });
      };

      // Text: the glyph boxes of each element's own text nodes.
      const textOwners = new Map<Element, Box[]>();
      const range = document.createRange();
      const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
      for (let node = walker.nextNode(); node; node = walker.nextNode()) {
        if (!node.nodeValue?.trim()) continue;
        const owner = node.parentElement;
        if (!owner || owner.closest("svg, select, textarea, script, style, noscript, template") || hidden(owner))
          continue;
        range.selectNodeContents(node);
        const rects = [...range.getClientRects()].map(box);
        if (!rects.length) continue;
        textOwners.set(owner, [...(textOwners.get(owner) ?? []), ...rects]);
      }
      for (const [owner, rects] of textOwners) add(owner, rects, false);
      // A control that paints nothing and shows nothing of its own, such as a row's link stretched over the whole row
      // under its text, can't hide anything.
      const holdsText = new Set<Element>();
      for (const owner of textOwners.keys())
        for (let current: Element | null = owner; current && !holdsText.has(current); current = current.parentElement)
          holdsText.add(current);
      const showsSomething = (control: Element) =>
        surface(control) ||
        holdsText.has(control) ||
        [...control.querySelectorAll("svg, img")].some(item => !hidden(item));
      for (const control of document.querySelectorAll(controlSelector)) {
        if (hidden(control) || !showsSomething(control)) continue;
        add(control, [...control.getClientRects()].map(box), true);
      }

      const findings: string[] = [];
      const seen = new Set<string>();
      const report = (check: string, line: string) => {
        if (seen.has(line)) return;
        seen.add(line);
        findings.push(`${check}: ${line}`);
      };

      // 1. Escape: past the border box of any surface it sits on in its layer.
      for (const item of items) {
        if (!inScope(item.owner) || allowed(item.owner, "escape")) continue;
        const fontSize = Number.parseFloat(css(item.owner).fontSize) || 16;
        // Glyph boxes can be a little taller than a tight line box; allow for that vertically only.
        const slackX = 1.5,
          slackY = item.control ? 1.5 : Math.max(2, fontSize * 0.25);
        // Text can run out of its own element (a long word in a chip); a control is checked against its ancestors.
        for (
          let ancestor = item.control ? clippingParent(item.owner) : item.owner;
          ancestor && ancestor !== document.body;
        ) {
          if (surface(ancestor) && layer(ancestor) === item.layer) {
            const outer = ancestor.getBoundingClientRect();
            const overflow = {
              left: outer.left - item.extent.left,
              right: item.extent.right - outer.right,
              top: outer.top - item.extent.top,
              bottom: item.extent.bottom - outer.bottom,
            };
            if (
              overflow.left > slackX ||
              overflow.right > slackX ||
              overflow.top > slackY ||
              overflow.bottom > slackY
            ) {
              const sides = Object.entries(overflow)
                .filter(([side, value]) => value > (side === "left" || side === "right" ? slackX : slackY))
                .map(([side, value]) => `${Math.round(value)}px ${side}`)
                .join(", ");
              report(
                "escape",
                `${describe(item.owner)} (${round(item.extent)}) runs ${sides} past ${describe(ancestor)} (${round(box(outer))})`,
              );
              break;
            }
          }
          if (css(ancestor).position === "fixed") break;
          ancestor = clippingParent(ancestor);
        }
      }

      // 2. Overlap: text into a control or other text of the same layer.
      type Piece = { item: Item; rect: Box };
      const pieces: Piece[] = items
        .flatMap(item => item.rects.map(rect => ({ item, rect })))
        .sort((a, b) => a.rect.top - b.rect.top);
      for (let i = 0; i < pieces.length; i++) {
        const a = pieces[i];
        for (let j = i + 1; j < pieces.length && pieces[j].rect.top < a.rect.bottom; j++) {
          const b = pieces[j];
          if (a.item === b.item || a.item.layer !== b.item.layer || (a.item.control && b.item.control)) continue;
          const [text, other] = a.item.control ? [b, a] : [a, b];
          if (!inScope(text.item.owner) && !inScope(other.item.owner)) continue;
          // Text inside a control belongs to it.
          if (other.item.control && other.item.owner.contains(text.item.owner)) continue;
          const shared = intersect(a.rect, b.rect);
          if (width(shared) <= 2 || height(shared) <= Math.max(3, 0.4 * Math.min(height(a.rect), height(b.rect))))
            continue;
          if (allowed(text.item.owner, "overlap") || allowed(other.item.owner, "overlap")) continue;
          report(
            "overlap",
            `${describe(text.item.owner)} (${round(text.rect)}) runs into ${other.item.control ? "control" : "text"} ${describe(other.item.owner)} (${round(other.rect)})`,
          );
        }
      }

      // 3. Under a strip: page content under a fixed full-height surface such as the sidebar or a docked side panel.
      const strips = [...document.querySelectorAll("body *")].filter(element => {
        if (css(element).position !== "fixed" || hidden(element) || element.closest("[aria-modal=true]")) return false;
        const rect = element.getBoundingClientRect();
        return rect.height >= innerHeight * 0.8 && rect.width < innerWidth * 0.8 && surface(element);
      });
      for (const strip of strips) {
        const area = intersect(box(strip.getBoundingClientRect()), visibleArea(strip));
        for (const item of items) {
          if (item.layer !== document.documentElement || !inScope(item.owner) || allowed(item.owner, "strip")) continue;
          const shared = intersect(item.extent, area);
          if (width(shared) > 2 && height(shared) > 2)
            report(
              "under a strip",
              `${describe(item.owner)} (${round(item.extent)}) lies under ${describe(strip)} (${round(area)})`,
            );
        }
      }

      // 4. Viewport: page content past the window's sides outside a scroller.
      const viewportWidth = document.documentElement.clientWidth;
      for (const item of items) {
        if (!inScope(item.owner) || allowed(item.owner, "viewport")) continue;
        if (item.extent.left < -1 || item.extent.right > viewportWidth + 1)
          report(
            "viewport",
            `${describe(item.owner)} (${round(item.extent)}) reaches past the ${viewportWidth}px window`,
          );
      }
      return findings;
    },
    { scope, allowances },
  );
}

/** Fails, listing every escape, when visible text or a control runs out of its box or into another control. */
export async function expectNoEscapedText(
  page: Page,
  scope?: string,
  { soft = false, label = "" }: { soft?: boolean; label?: string } = {},
) {
  const findings = await findEscapedText(page, scope);
  const message = `${label ? `${label}: ` : ""}text and controls stay inside their boxes and clear of each other`;
  (soft ? expect.soft(findings, message) : expect(findings, message)).toEqual([]);
}

import { expect, type Locator, type Page } from "@playwright/test";

export async function widenText(elements: Locator) {
  await elements.evaluateAll(elements => {
    const sizes = elements.map(element => Number.parseFloat(getComputedStyle(element).fontSize));
    elements.forEach((element, index) => {
      (element as HTMLElement).style.fontSize = `${sizes[index] * 1.2}px`;
    });
  });
}

export async function expectContainedMobileGeometry(page: Page) {
  // A tab bar brings its selected tab into view a frame after a resize. Poll in real time (pages may use a fake
  // clock that never fires animation frames) and audit afterwards either way, so a real escape still fails below.
  await expect
    .poll(
      () =>
        page.evaluate(() =>
          [...document.querySelectorAll<HTMLElement>("[role=tablist]")].every(list => {
            const selected = list.querySelector<HTMLElement>('[aria-selected="true"]');
            if (!selected || list.scrollWidth <= list.clientWidth + 1) return true;
            const outer = list.getBoundingClientRect(),
              inner = selected.getBoundingClientRect();
            return inner.left >= outer.left - 1 && inner.right <= outer.right + 1;
          }),
        ),
      { timeout: 2_000 },
    )
    .toBe(true)
    .catch(() => {});
  const audit = await page.evaluate(() => {
    const visible = (element: HTMLElement) => {
      const style = getComputedStyle(element);
      const rect = element.getBoundingClientRect();
      return style.display !== "none" && style.visibility !== "hidden" && rect.width > 0 && rect.height > 0;
    };
    const identify = (element: HTMLElement) => {
      const role = element.getAttribute("role");
      const classes = [...element.classList].slice(0, 3).join(".");
      const text = element.textContent?.replace(/\s+/g, " ").trim().slice(0, 36);
      return `${element.tagName.toLowerCase()}${element.id ? `#${element.id}` : ""}${classes ? `.${classes}` : ""}${role ? `[role=${role}]` : ""}${text ? ` “${text}”` : ""}`;
    };
    const hasLocalScrollOwner = (element: HTMLElement) => {
      let parent = element.parentElement;
      while (parent && parent !== document.body) {
        const style = getComputedStyle(parent);
        if (/(auto|scroll)/.test(style.overflowX) && parent.scrollWidth > parent.clientWidth + 1) return true;
        parent = parent.parentElement;
      }
      return false;
    };
    const viewportEscapes: string[] = [];
    for (const element of document.querySelectorAll<HTMLElement>("body *")) {
      if (!visible(element)) continue;
      const rect = element.getBoundingClientRect();
      if (rect.left >= -1 && rect.right <= window.innerWidth + 1) continue;
      if (hasLocalScrollOwner(element)) continue;
      viewportEscapes.push(`${identify(element)} [${Math.round(rect.left)}, ${Math.round(rect.right)}]`);
      if (viewportEscapes.length === 12) break;
    }

    const groupEscapes: string[] = [];
    const groups = document.querySelectorAll<HTMLElement>(
      ".mobile-navigation, .dialog-actions, .panel-heading-actions, .sources-heading-actions, .playlist-toolbar-actions, [role=tablist]",
    );
    for (const group of groups) {
      if (!visible(group)) continue;
      const groupRect = group.getBoundingClientRect();
      const scrollable =
        /(auto|scroll)/.test(getComputedStyle(group).overflowX) && group.scrollWidth > group.clientWidth + 1;
      const controls = group.querySelectorAll<HTMLElement>("a, button, [role=tab]");
      for (const control of controls) {
        if (
          !visible(control) ||
          control.closest(
            ".mobile-navigation, .dialog-actions, .panel-heading-actions, .sources-heading-actions, .playlist-toolbar-actions, [role=tablist]",
          ) !== group
        )
          continue;
        if (scrollable && control.getAttribute("aria-selected") !== "true") continue;
        const rect = control.getBoundingClientRect();
        if (rect.left < groupRect.left - 1 || rect.right > groupRect.right + 1)
          groupEscapes.push(
            `${identify(control)} [${Math.round(rect.left)}, ${Math.round(rect.right)}] outside ${identify(group)} ` +
              `[${Math.round(groupRect.left)}, ${Math.round(groupRect.right)}], scroll ${Math.round(group.scrollLeft)}/${group.scrollWidth - group.clientWidth}`,
          );
      }
    }

    const undersizedTargets: string[] = [];
    const targets = new Set(
      document.querySelectorAll<HTMLElement>(
        "button, [role=button], [role=tab], [role=switch], [role=option], summary, [data-slot=button], .mobile-navigation a",
      ),
    );
    const touchTargets = window.innerWidth <= 899 || matchMedia("(pointer: coarse)").matches;
    for (const target of touchTargets ? targets : []) {
      if (!visible(target) || target.matches(":disabled")) continue;
      const rect = target.getBoundingClientRect();
      if (target.matches('[data-slot="checkbox"]')) {
        const hit = getComputedStyle(target, "::after");
        if (hit.content !== "none" && Number.parseFloat(hit.width) >= 44 && Number.parseFloat(hit.height) >= 44)
          continue;
      }
      // A switch looks 32px tall; its ::after area provides the 44px target.
      if (target.matches(".ui-switch")) {
        const hit = getComputedStyle(target, "::after");
        if (hit.content !== "none" && Number.parseFloat(hit.minWidth) >= 44 && Number.parseFloat(hit.minHeight) >= 44)
          continue;
      }
      // Buttons look 40px tall (Material 3); their ::after area provides the 44px target.
      if (target.matches('[data-slot="button"], .touch-target')) {
        const hit = getComputedStyle(target, "::after");
        if (
          hit.content !== "none" &&
          Number.parseFloat(hit.minWidth) >= 44 &&
          Number.parseFloat(hit.minHeight) >= 44 &&
          rect.height >= 39
        )
          continue;
      }
      if (target.matches(".add-chip")) {
        const hit = getComputedStyle(target, "::after");
        if (
          !matchMedia("(pointer: coarse)").matches ||
          (hit.content !== "none" && Number.parseFloat(hit.minWidth) >= 44 && Number.parseFloat(hit.minHeight) >= 44)
        )
          continue;
      }
      if (rect.width < 43 || rect.height < 43)
        undersizedTargets.push(`${identify(target)} ${Math.round(rect.width)}×${Math.round(rect.height)}`);
      if (undersizedTargets.length === 12) break;
    }
    const navReserveErrors: string[] = [];
    const mobileNav = document.querySelector<HTMLElement>(".mobile-navigation");
    const workspace = document.querySelector<HTMLElement>(".workspace");
    if (mobileNav && workspace && visible(mobileNav)) {
      const navHeight = mobileNav.getBoundingClientRect().height;
      const reserved = Number.parseFloat(getComputedStyle(workspace).paddingBottom);
      if (reserved + 1 < navHeight)
        navReserveErrors.push(
          `workspace reserves ${Math.round(reserved)}px for a ${Math.round(navHeight)}px navigation bar`,
        );
    }
    return { viewportEscapes, groupEscapes, undersizedTargets, navReserveErrors };
  });
  expect(audit.viewportEscapes, "visible descendants must stay in the viewport or a local horizontal scroller").toEqual(
    [],
  );
  expect(audit.groupEscapes, "controls must stay inside their navigation/action outline").toEqual([]);
  expect(audit.undersizedTargets, "touch controls must provide a 44px target").toEqual([]);
  expect(audit.navReserveErrors, "fixed mobile navigation must have matching content clearance").toEqual([]);
}

/** Words that wrap onto a second line inside the given elements. Text should break between words, never inside one. */
export async function brokenWords(elements: Locator) {
  return elements.evaluateAll(elements =>
    elements.flatMap(element => {
      const broken: string[] = [];
      const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
      for (let node = walker.nextNode(); node; node = walker.nextNode())
        for (const match of (node.nodeValue ?? "").matchAll(/[\p{L}\p{N}]+/gu)) {
          const range = document.createRange();
          range.setStart(node, match.index);
          range.setEnd(node, match.index + match[0].length);
          const lines = new Set(
            [...range.getClientRects()].filter(rect => rect.width > 0).map(rect => Math.round(rect.top)),
          );
          if (lines.size > 1) broken.push(match[0]);
        }
      return broken;
    }),
  );
}

/** The area a finger can hit: a control's own box, or its ::after touch area when that is larger (Material 3 buttons look 40px and tap at 44px). */
export async function touchTarget(control: Locator) {
  const bounds = (await control.boundingBox())!;
  const hit = await control.evaluate(element => {
    const area = getComputedStyle(element, "::after");
    const after =
      area.content === "none"
        ? { width: 0, height: 0 }
        : {
            width: Math.max(Number.parseFloat(area.minWidth) || 0, Number.parseFloat(area.width) || 0),
            height: Math.max(Number.parseFloat(area.minHeight) || 0, Number.parseFloat(area.height) || 0),
          };
    // A label wrapping the control activates it too, so its box is part of the tap target.
    const label = element.closest("label")?.getBoundingClientRect();
    return { width: Math.max(after.width, label?.width ?? 0), height: Math.max(after.height, label?.height ?? 0) };
  });
  return {
    width: Math.max(bounds.width, hit.width),
    height: Math.max(bounds.height, hit.height),
    visualHeight: bounds.height,
  };
}

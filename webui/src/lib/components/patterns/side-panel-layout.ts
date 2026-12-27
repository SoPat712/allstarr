export function sidePanelLayout(
  viewportWidth: number,
  contentWidth: number,
  options: { width?: number; share?: number; minimumContentWidth?: number } = {},
): { width: number; docked: boolean } {
  const preferredWidth = viewportWidth < 1440 ? Math.min(420, viewportWidth * 0.36) : 480;
  const width =
    viewportWidth < 900
      ? viewportWidth
      : options.width === undefined
        ? preferredWidth
        : Math.min(options.width, viewportWidth * (options.share ?? 0.4));
  return { width, docked: viewportWidth >= 900 && contentWidth - width >= (options.minimumContentWidth ?? 520) };
}

export function sidePanelResizeWidth(requestedWidth: number, defaultWidth: number, contentWidth: number) {
  const maximum = Math.max(defaultWidth, contentWidth - 360);
  return Math.min(maximum, Math.max(defaultWidth, Number.isFinite(requestedWidth) ? requestedWidth : defaultWidth));
}

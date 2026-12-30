const ADMIN_BASE_PATH = /^\/(?:[A-Za-z0-9_-]+)(?:\/(?:[A-Za-z0-9_-]+))*$/;

function readAdminBasePath(): string {
  const dom = (globalThis as typeof globalThis & { document?: Document }).document;
  if (!dom) return "";

  let configured: string;
  try {
    configured = dom.querySelector('meta[name="allstarr-base-path"]')?.getAttribute("content")?.trim() ?? "";
  } catch {
    return "";
  }
  if (!configured || configured === "/") return "";

  const normalized = configured.endsWith("/") ? configured.slice(0, -1) : configured;
  return ADMIN_BASE_PATH.test(normalized) ? normalized : "";
}

/** Puts the configured mount path before a root-relative address. Hash routes, relative and external URLs stay as they are. */
export function adminUrl(path: string): string {
  if (!path || !path.startsWith("/") || path.startsWith("//") || path.startsWith("/\\")) return path;

  const basePath = readAdminBasePath();
  if (!basePath) return path;

  if (
    path === basePath ||
    path.startsWith(`${basePath}/`) ||
    path.startsWith(`${basePath}?`) ||
    path.startsWith(`${basePath}#`)
  )
    return path;

  return path === "/" ? `${basePath}/` : `${basePath}${path}`;
}

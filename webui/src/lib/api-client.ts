import { adminUrl } from "./admin-url";

/**
 * Allstarr takes changes only from the dashboard's own pages. This header tells it which requests those are where the
 * browser doesn't: over plain HTTP, behind a reverse proxy.
 */
export const dashboardHeader = ["X-Allstarr-Dashboard", "1"] as const;

/**
 * Sent on the window when Allstarr answers that nobody is signed in. A sign-in can run out while a page stays open, and
 * the page then goes back to signing in instead of every view reporting the refusal. The sign-in's own addresses are
 * left out: a wrong password is refused the same way.
 */
export const signInRefused = "allstarr:sign-in-refused";

export async function request(input: RequestInfo | URL, init?: RequestInit) {
  const requestInput = typeof input === "string" ? adminUrl(input) : input;
  const headers = new Headers(init?.headers);
  headers.set(...dashboardHeader);
  const response = await fetch(requestInput, {
    cache: "no-store",
    credentials: "same-origin",
    ...init,
    headers,
  }).catch((cause: unknown) => {
    throw cause instanceof TypeError ? new NoAnswerError(cause) : cause;
  });

  if (!response.ok) {
    if (response.status === 401 && typeof window !== "undefined" && !signInAddress(requestInput))
      window.dispatchEvent(new Event(signInRefused));
    const body = normalizeResponse(await response.json().catch(() => null));
    throw new ApiError(response.status, response.statusText, body);
  }
  return response;
}

function signInAddress(input: RequestInfo | URL) {
  const address = typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
  return address.includes("/api/admin/auth/");
}

/** The request never got an answer: browsers only say "Load failed" or "Failed to fetch" then. */
class NoAnswerError extends TypeError {
  constructor(cause: unknown) {
    super("Allstarr didn't answer. It may be restarting, so try again in a moment.", { cause });
  }
}

export class ApiError extends Error {
  constructor(
    readonly status: number,
    statusText: string,
    readonly details: unknown,
  ) {
    const body = details as { error?: string; message?: string; stage?: string } | null;
    const message = body?.error || body?.message || `${status} ${statusText}`;
    // Short failure codes need their stage for context; full sentences stand on their own.
    super(body?.stage && !/\s/.test(message) ? `${body.stage}: ${message}` : message);
  }
}

export async function json<T>(input: RequestInfo | URL, init?: RequestInit): Promise<T> {
  const response = await request(input, init);
  if (response.status === 204) return undefined as T;
  return normalizeResponse(await response.json()) as T;
}

/** A request that sends its body as JSON, with the page's CSRF token where the server asks for one. */
export const jsonBody = (method: string, body: unknown, csrfToken?: string): RequestInit => ({
  method,
  headers: { "Content-Type": "application/json", ...(csrfToken === undefined ? {} : { "X-Allstarr-CSRF": csrfToken }) },
  body: JSON.stringify(body),
});

export function normalizeResponse(value: unknown): unknown {
  if (Array.isArray(value)) return value.map(normalizeResponse);
  if (!value || typeof value !== "object") return value;
  return Object.fromEntries(
    Object.entries(value).map(([key, item]) => [key[0].toLowerCase() + key.slice(1), normalizeResponse(item)]),
  );
}

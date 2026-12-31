import { adminUrl } from "./admin-url";

/** Marks a request as the dashboard's own. Allstarr takes changes from nowhere else, and over plain HTTP the browser
 *  doesn't say where a request comes from. */
export const dashboardHeader = ["X-Allstarr-Dashboard", "1"] as const;

/** Sent on the window when Allstarr answers that nobody is signed in, so the page can go back to signing in. Not for the
 *  sign-in's own addresses: a wrong password is refused the same way. */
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
    // Some answers put a title in `error` and the sentence that helps in `message`.
    const sentence = [body?.error, body?.message].find(text => /\s.*[.!?]$/.test(text ?? ""));
    const message = sentence || body?.error || body?.message || `${status} ${statusText}`;
    // Short failure codes need their stage for context; full sentences stand on their own.
    super(body?.stage && !/\s/.test(message) ? `${body.stage}: ${message}` : message);
    this.explained = sentence !== undefined;
  }
  /** Whether Allstarr said in a sentence what went wrong, rather than with a code or a bare status. */
  readonly explained: boolean;
}

/** What to show when a request fails: Allstarr's own reason when it gave one, else the page's words. */
export const failureReason = (cause: unknown, fallback: string) =>
  cause instanceof NoAnswerError || (cause instanceof ApiError && cause.explained) ? cause.message : fallback;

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

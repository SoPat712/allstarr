import { json } from "./api-client";

/** The running version and the newest one meant for it; `notice` says whether Home shows it. */
export type NewVersion = {
  enabled: boolean;
  running: string;
  runningUrl: string;
  newest: string | null;
  newestUrl: string | null;
  newer: boolean;
  notice: boolean;
};

const base = "/api/admin/new-version";

/** A reply without a running version tells nothing, so nothing is shown for it. */
const known = (value: NewVersion | null | undefined) => (value?.running ? value : null);

export const newVersion = {
  get: () => json<NewVersion>(base).then(known),
  /** "Not now": this version stays off Home for good. */
  hide: (version: string) =>
    json<NewVersion>(`${base}/hide`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ version }),
    }).then(known),
};

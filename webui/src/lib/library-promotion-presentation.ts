import type {
  LibraryRequest,
  PromotionRun,
  PromotionSource,
  PromotionTrack,
  QualityCheck,
} from "./library-promotion-api";
import type { ProviderDefinition } from "./api";
import { providerDisplayName } from "./sources";
import { humanize } from "./activity";
import { formatDecimal } from "./intelligence";

type Tone = "ok" | "info" | "warn" | "neutral" | "stop";
const sourceNames: Record<string, string> = {
  qobuz: "Qobuz",
  deezer: "Deezer",
  tidal: "Tidal",
  apple: "Apple Music",
  "apple-musickit": "Apple Music",
  "apple-music": "Apple Music",
  amazon: "Amazon Music",
};
export const sourceName = (id: string, providers: ProviderDefinition[] = []) =>
  providerDisplayName(providers, id, sourceNames[id.toLowerCase()] ?? humanize(id));
export const frequency = (hz: number) => formatDecimal(hz / 1000);
export function sourceQuality(source: { codec?: string | null; bitDepth?: number | null; sampleRate?: number | null }) {
  return [
    source.codec?.toUpperCase(),
    source.bitDepth && source.sampleRate
      ? `${source.bitDepth}/${source.sampleRate === 44100 ? "44" : frequency(source.sampleRate)}`
      : source.sampleRate
        ? `${frequency(source.sampleRate)} kHz`
        : null,
  ]
    .filter(Boolean)
    .join(" ");
}
export function sourceLabel(source: PromotionSource, providers: ProviderDefinition[] = [], detailed = false) {
  const quality =
    detailed && source.codec && source.bitDepth && source.sampleRate
      ? `${source.codec.toUpperCase()} ${source.bitDepth}-bit / ${frequency(source.sampleRate)} kHz`
      : sourceQuality(source);
  return `${sourceName(source.provider, providers)}${quality ? ` · ${quality}` : ""}`;
}
export const promotionArtwork = (reference?: string | null) =>
  reference?.startsWith("ext-") ? `/api/admin/downloads/artwork/${encodeURIComponent(reference)}` : reference;
export function promotionGroup(run: PromotionRun): { id: string; label: string; chip: string; tone: Tone } {
  if (run.state === "needs-look" || run.counts.needsLook > 0)
    return { id: "needs-look", label: "Needs a look", chip: "Check", tone: "warn" };
  if (run.state === "added") return { id: "added", label: "Added today", chip: "In library", tone: "ok" };
  if (run.outcome === "Cancelled") return { id: "cancelled", label: "Cancelled", chip: "Cancelled", tone: "neutral" };
  if (run.state === "skipped" || run.state === "finished")
    return { id: "finished", label: "Finished", chip: "Skipped", tone: "neutral" };
  return { id: "active", label: "Adding now", chip: "Adding", tone: "info" };
}
export function promotionProgress(run: PromotionRun) {
  const already = run.tracks.filter(track => track.steps.some(step => step.name === "Dedupe")).length;
  const skipped = run.tracks.filter(
    track => track.outcome === "Skipped" && !track.steps.some(step => step.name === "Dedupe"),
  ).length;
  const total = Math.max(0, run.counts.total - already - skipped),
    added = Math.max(0, Math.min(total, run.counts.added - already));
  return {
    added,
    total,
    percent: total ? (added / total) * 100 : 0,
    label: `${added} of ${total} ${total === 1 ? "song" : "songs"}`,
  };
}
function songDone(track: PromotionTrack) {
  return (
    track.steps.some(step => step.name === "Dedupe") ||
    track.steps.some(step => step.name === "Handover" && step.outcome === "Complete")
  );
}
/** When a song's download, waiting its turn on a paced service account, starts; null once it started or ended. */
export function songWaitingUntil(track: PromotionTrack, now = Date.now()) {
  if (
    !track.waitingUntil ||
    songDone(track) ||
    ["Needs review", "Skipped", "Cancelled", "Failed", "Placed"].includes(track.outcome)
  )
    return null;
  const at = Date.parse(track.waitingUntil);
  return Number.isFinite(at) && at > now ? track.waitingUntil : null;
}
/** The soonest paced start among a run's songs. */
export function promotionWaitingUntil(run: { tracks?: PromotionTrack[] | null }, now = Date.now()) {
  const times = (run.tracks ?? [])
    .map(track => songWaitingUntil(track, now))
    .filter((value): value is string => value != null);
  return times.length
    ? times.reduce((soonest, value) => (Date.parse(value) < Date.parse(soonest) ? value : soonest))
    : null;
}
/** The line under a song: when a paced download starts, else the song's own reason. */
export function songDetail(track: PromotionTrack, now = Date.now()) {
  const until = songWaitingUntil(track, now);
  return until
    ? `Waiting its turn on a paced account · starts ${new Date(until).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" })}`
    : track.reason;
}
export function songStatus(track: PromotionTrack, cancelled = false, waiting = false): { text: string; tone: Tone } {
  if (songDone(track)) return { text: "Done", tone: "ok" };
  if (cancelled) return { text: "Cancelled", tone: "neutral" };
  if (track.outcome === "Needs review") return { text: "Needs a look", tone: "warn" };
  if (track.outcome === "Skipped" || track.outcome === "Cancelled") return { text: track.outcome, tone: "neutral" };
  if (songWaitingUntil(track)) return { text: "Waiting its turn", tone: "neutral" };
  if (waiting && track.outcome === "Queued") return { text: "Queued", tone: "neutral" };
  return track.outcome === "Queued" && track.steps.length === 0
    ? { text: "Queued", tone: "neutral" }
    : { text: "Now", tone: "info" };
}
export function activePromotion(run: PromotionRun) {
  return run.state === "active" || run.state === "needs-look" || run.counts.needsLook > 0;
}
export function canCancelPromotion(run: PromotionRun) {
  return activePromotion(run) && !["Placed", "Cancelled", "Failed"].includes(run.outcome);
}
// A run that failed, was cancelled, or whose library confirmation failed continues where it stopped; it never starts over.
export function canResumePromotion(run: PromotionRun) {
  return (
    ["Failed", "Cancelled"].includes(run.outcome) ||
    run.tracks.some(track =>
      track.steps.some(step => ["Refresh", "Handover"].includes(step.name) && step.outcome === "Failed"),
    )
  );
}
// A song held because no source had it, or because the library folder would not take it, is tried again with the run.
export function canRetrySong(run: PromotionRun, track: PromotionTrack) {
  return (
    run.outcome === "Needs review" && track.outcome === "Needs review" && ["Acquire", "Placement"].includes(track.step)
  );
}
export function resumeLabel(run: PromotionRun) {
  return run.outcome === "Cancelled" ? "Resume adding" : "Try again";
}
export function qualityWording(check?: QualityCheck | null, reason?: string): { title: string; detail: string } {
  if (!check)
    return {
      title: "This copy needs a look.",
      detail: reason || "Review this source before adding it to your library.",
    };
  const cutoff =
    check.effectiveBandwidthHz != null && Number.isFinite(check.effectiveBandwidthHz) && check.effectiveBandwidthHz > 0
      ? frequency(check.effectiveBandwidthHz)
      : null;
  if (check.verdict === "lossy-transcode-suspected")
    return {
      title: "This copy looks upscaled from MP3.",
      detail: cutoff
        ? `Its sound stops at about ${cutoff} kHz, where a real CD-quality file keeps going to about 20 kHz.`
        : "The lossless check found signs of a lossy source. No reliable sound cut-off was measured.",
    };
  if (check.verdict === "upsampled")
    return {
      title: "This copy looks upsampled.",
      detail: `${check.likelySourceRate ? `It appears to come from a ${frequency(check.likelySourceRate)} kHz source. ` : ""}${cutoff ? `Its sound stops at about ${cutoff} kHz, below the claimed ${frequency(check.claimedSampleRate)} kHz sample rate.` : "The lossless check could not confirm the claimed sample rate."}`,
    };
  if (check.verdict === "padded-bit-depth")
    return {
      title: "This copy looks padded to a higher bit depth.",
      detail: `It claims ${check.claimedBitDepth}-bit audio, but the extra bits do not contain the detail expected at that depth.`,
    };
  if (check.verdict === "standard" || check.verdict === "true-hi-res")
    return {
      title: "This copy passed the lossless check.",
      detail: reason || "Review the remaining step before adding this song.",
    };
  return {
    title: "The lossless check could not confirm this copy.",
    detail: cutoff
      ? `Its measured sound cut-off is about ${cutoff} kHz. The result is uncertain; try another source or review this copy.`
      : "No reliable sound cut-off was measured. Try another source or review this copy.",
  };
}

export function promotionRequestStatus(state: string): { text: string; tone: Tone } {
  return (
    (
      {
        pending: { text: "Requested · waiting for an admin", tone: "neutral" },
        waiting: { text: "Waiting for your allowance · starts by itself", tone: "neutral" },
        approved: { text: "Approved · adding to the library", tone: "info" },
        added: { text: "In library", tone: "ok" },
        declined: { text: "Request declined", tone: "neutral" },
        cancelled: { text: "Request cancelled", tone: "neutral" },
        failed: { text: "Adding needs a look", tone: "warn" },
      } satisfies Record<string, { text: string; tone: Tone }>
    )[state as "pending"] ?? { text: "Request status unavailable", tone: "neutral" }
  );
}
export function requestSummary(request: Pick<LibraryRequest, "artist" | "songCount" | "requester">) {
  return `${request.artist} · requested by ${request.requester?.displayName || "a listener"} · ${request.songCount} ${request.songCount === 1 ? "song" : "songs"}`;
}
export function requestLibraryFact(already: number, total: number) {
  if (already <= 0) return total === 1 ? "Its song is not there yet" : `None of its ${total} songs`;
  if (already >= total) return total === 1 ? "Its song is already there" : `All ${total} songs`;
  return `${already} of its ${total} songs`;
}

type TimelineStep = {
  title: string;
  detail: string;
  tone: Tone;
  state: "complete" | "current" | "upcoming" | "skipped";
};
type TimelineStage = { steps: string[]; title: string };
type StageEntry = { track: PromotionTrack; step: PromotionTrack["steps"][number] };

const timelineStages: TimelineStage[] = [
  { steps: ["Acquire"], title: "Download the best copy" },
  { steps: ["Quality"], title: "Check the copy is really lossless" },
  { steps: ["Tags"], title: "Tag from MusicBrainz" },
  { steps: ["Lyrics", "ReplayGain"], title: "Synced lyrics and ReplayGain" },
  { steps: ["Placement", "Refresh"], title: "Place in the library folder and rescan" },
  { steps: ["Handover"], title: "Switch playlists and hearts to the library copy" },
];
const turnedOff = (run: PromotionRun, key: string) =>
  !!run.profileSteps?.some(step => step.key === key && !step.enabled);
const passedCheck = (track: PromotionTrack) =>
  !!track.qualityCheck && ["standard", "true-hi-res"].includes(track.qualityCheck.verdict);
const reasons = (entries: StageEntry[]) =>
  [...new Set(entries.map(({ step }) => step.reason).filter(Boolean))].join(" · ");

export function promotionTimeline(run: PromotionRun, definitions: ProviderDefinition[] = []): TimelineStep[] {
  return timelineStages.map(stage => {
    const entries = run.tracks.flatMap(track =>
      track.steps.filter(step => stage.steps.includes(step.name)).map(step => ({ track, step })),
    );
    return entries.length ? reachedStage(run, stage, entries, definitions) : unreachedStage(run, stage);
  });
}

function unreachedStage(run: PromotionRun, { steps, title }: TimelineStage): TimelineStep {
  const off = (what: string): TimelineStep => ({
    title: what,
    detail: "Off in your profile",
    tone: "neutral",
    state: "skipped",
  });
  if (steps[0] === "Quality" && turnedOff(run, "quality")) return off("Lossless check is off");
  if (steps[0] === "Tags" && turnedOff(run, "tags-cover")) return off("Tags and cover art are off");
  if (steps[0] === "Lyrics" && turnedOff(run, "lyrics") && turnedOff(run, "replaygain"))
    return off("Lyrics and ReplayGain are off");
  if (run.outcome === "Cancelled")
    return { title, detail: "Not started; adding was cancelled", tone: "neutral", state: "skipped" };
  const working = run.tracks.find(track => track.outcome === "Running" && steps.includes(track.step));
  if (working) return { title, detail: working.reason || "Working", tone: "info", state: "current" };
  const detail = steps[0] === "Handover" ? "After the library finds the files" : "Next";
  return { title, detail, tone: "neutral", state: "upcoming" };
}

function reachedStage(
  run: PromotionRun,
  stage: TimelineStage,
  entries: StageEntry[],
  definitions: ProviderDefinition[],
): TimelineStep {
  const quality = stage.steps[0] === "Quality";
  const complete = entries.filter(({ step }) => step.outcome === "Complete");
  const cancelled = entries.some(({ step }) => step.outcome === "Cancelled");
  // A step stopped by Cancel is over too.
  const unfinished = entries.filter(
    ({ step }) => !["Complete", "Skipped", "None fits", "Cancelled"].includes(step.outcome),
  );
  const pending = unfinished.length > 0 || (run.outcome !== "Cancelled" && stageMissesSongs(run, stage));
  if (!pending && !complete.length && cancelled)
    return { title: stage.title, detail: "Stopped when adding was cancelled", state: "skipped", tone: "neutral" };

  const skipped =
    (quality && turnedOff(run, "quality")) ||
    (stage.steps[0] === "Tags" && turnedOff(run, "tags-cover")) ||
    entries.every(({ step }) => step.outcome === "Skipped" || /disabled|off in your profile/i.test(step.reason));
  const warn = entries.some(
    ({ track, step }) =>
      step.outcome === "Failed" || (step.outcome === "Needs review" && !(quality && track.approvedByUserId)),
  );
  const accepted = quality
    ? entries.filter(
        ({ track, step }) =>
          track.approvedByUserId || (step.outcome === "Complete" && track.qualityCheck && !passedCheck(track)),
      )
    : [];

  const approvals = [
    ...new Set(entries.flatMap(({ track }) => (track.approvalReason ? [`Accepted: ${track.approvalReason}`] : []))),
  ];
  let detail = reasons(entries);
  if (accepted.length) detail = approvals.join(" · ") || detail;
  else if (pending) detail = reasons(unfinished) || "Waiting for the remaining songs";
  else if (quality && !skipped && !warn && complete.every(({ track }) => passedCheck(track)))
    detail = "No upscaled files found";
  if (!pending && complete.length && cancelled)
    detail = [detail, "The rest stopped when adding was cancelled"].filter(Boolean).join(" · ");

  const progress = { pending, skipped, warn, complete, accepted };
  return {
    title: reachedTitle(run, stage.steps[0], entries, progress, definitions),
    detail,
    state: skipped ? "skipped" : pending ? "current" : "complete",
    tone: skipped ? "neutral" : warn || accepted.length ? "warn" : pending ? "info" : "ok",
  };
}

/** Whether a song that is still being added has no result yet for a step of this stage that is turned on. */
function stageMissesSongs(run: PromotionRun, { steps }: TimelineStage) {
  const required = steps.filter(
    name => !["Lyrics", "ReplayGain"].includes(name) || !turnedOff(run, name.toLowerCase()),
  );
  return run.tracks
    .filter(track => track.outcome !== "Skipped")
    .some(track =>
      required.some(
        name =>
          !track.steps.some(step => step.name === name && ["Complete", "Skipped", "None fits"].includes(step.outcome)),
      ),
    );
}

function reachedTitle(
  run: PromotionRun,
  stage: string,
  entries: StageEntry[],
  progress: { pending: boolean; skipped: boolean; warn: boolean; complete: StageEntry[]; accepted: StageEntry[] },
  definitions: ProviderDefinition[],
) {
  const { pending, skipped, warn, complete, accepted } = progress;
  const songsOf = (list: StageEntry[]) => {
    const count = new Set(list.map(({ track }) => track.recordingId)).size;
    return `${count} ${count === 1 ? "song" : "songs"}`;
  };
  switch (stage) {
    case "Acquire": {
      if (!complete.length) return "Downloading the best copy";
      const sources = new Set(
        complete.flatMap(({ track }) => (track.provider ? [sourceName(track.provider, definitions)] : [])),
      );
      return `Downloaded ${songsOf(complete)}${sources.size ? ` from ${[...sources].join(" and ")}` : ""}`;
    }
    case "Quality":
      if (skipped) return "Lossless check is off";
      if (warn) return "A copy needs a lossless check review";
      return accepted.length
        ? `${songsOf(accepted)} accepted after review`
        : `${songsOf(complete)} passed the lossless check`;
    case "Tags":
      if (pending) return "Tagging from MusicBrainz";
      return run.profileSteps?.find(step => step.key === "tags-cover")?.title.includes("MusicBrainz")
        ? "Tagged from MusicBrainz"
        : "Tags and cover art written";
    case "Lyrics": {
      const lyrics = entries.filter(({ step }) => step.name === "Lyrics");
      if (!lyrics.length || lyrics.some(({ step }) => step.outcome !== "None fits"))
        return "Synced lyrics and ReplayGain";
      return lyrics.length < entries.length
        ? "ReplayGain measured; no synced lyrics fit"
        : "No synced lyrics fit these songs";
    }
    case "Placement":
      return pending ? "Place in the library folder and rescan" : "Placed in the library folder and rescanned";
    default:
      if (turnedOff(run, "handover"))
        return pending ? "Waiting for library confirmation" : "Confirmed the library copy";
      return pending
        ? "Switch playlists and hearts to the library copy"
        : "Switched playlists and hearts to the library copy";
  }
}

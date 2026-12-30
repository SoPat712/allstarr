// The dashboard's pages: their places in the navigation, their addresses, their code and what each one is given.
import type { OnboardingState, Session } from "$lib/api";
import { BETTER_COPIES_OFFERED } from "$lib/library-better-copies";

export type Destination = {
  href: string;
  /** What every address under it starts with, where `href` opens only one of them. */
  prefix?: string;
  label: string;
  mobileLabel: string;
  icon: string;
  /** In the phone's bottom bar; the others are under More. */
  mobile: boolean;
};

export const reportDestination: Destination = {
  href: "#/report",
  label: "Report a problem",
  mobileLabel: "Report",
  icon: "report",
  mobile: false,
};
export const destinations: Destination[] = [
  { href: "#/", label: "Home", mobileLabel: "Home", icon: "home", mobile: true },
  {
    href: "#/library/playlists",
    prefix: "/library/",
    label: "Library",
    mobileLabel: "Library",
    icon: "library",
    mobile: true,
  },
  { href: "#/for-you", label: "For you", mobileLabel: "For you", icon: "headphones", mobile: true },
  {
    href: "#/sources/services",
    prefix: "/integrations/",
    label: "Sources",
    mobileLabel: "Sources",
    icon: "sources",
    mobile: false,
  },
  { href: "#/activity", label: "Activity", mobileLabel: "Activity", icon: "activity", mobile: true },
  { href: "#/settings", label: "Settings", mobileLabel: "Settings", icon: "settings", mobile: false },
  reportDestination,
];
export const preferencesDestination: Destination = {
  href: "#/settings/listening",
  label: "Listening settings",
  mobileLabel: "Listening",
  icon: "headphones",
  mobile: false,
};

// Library's pages, and whether listeners have them too; the others are for administrators.
const librarySections = (
  [
    ["playlists", "Playlists", true],
    ["smart", "Smart playlists", true],
    ["mappings", "Matches", true, "matches"],
    ["cached", "Cached", false],
    ["kept", "Kept", false],
    ["to-library", "To library", true],
    ["duplicates", "Duplicates", false],
    ["damaged", "Damaged", false],
    ["replace", "Replace songs", false],
    ["lyrics-and-covers", "Lyrics and covers", false],
    ["better-copies", "Better copies", true],
    ["wanted", "Wanted", true],
    ["import", "Move your music", true],
  ] as [id: string, label: string, everyone: boolean, address?: string][]
)
  .filter(([id]) => BETTER_COPIES_OFFERED || id !== "better-copies")
  .map(([id, label, everyone, address = id]) => ({ id, label, everyone, href: `#/library/${address}` }));

export const librarySectionsFor = (administrator: boolean) =>
  librarySections.filter(item => administrator || item.everyone);

// Addresses read like the labels people see; the older ones still open the same pages.
const movedPages: Record<string, string> = {
  "/home": "/",
  "/intelligence": "/for-you",
  "/library": "/library/playlists",
  "/library/link": "/library/playlists",
  "/library/injected": "/library/playlists",
  "/library/external": "/library/playlists",
  "/library/matches": "/library/mappings",
  "/library/missing": "/library/mappings",
  "/library/migration": "/library/mappings",
  "/sources": "/integrations/services",
  "/integrations/extensions": "/integrations/services",
  "/integrations/routing": "/settings/sources",
  "/preferences": "/settings/listening",
  "/settings/accounts": "/integrations/accounts",
  "/settings/extensions": "/integrations/services",
  "/settings/routing": "/settings/sources",
};

/** The page an address opens. */
export function routeFor(path: string, administrator: boolean): string {
  // What a music app needs to sign in sits with the rest of a person's settings.
  if (path === "/connect" || path === "/getting-started")
    return administrator ? "/settings/apps" : "/settings/listening";
  path = path.replace(/^\/sources\//, "/integrations/");
  return movedPages[path] ?? path;
}

/** Whether a page is for administrators only. */
export const administratorsOnly = (route: string) =>
  (route.startsWith("/settings/") &&
    !/^\/settings\/(listening|appearance|adding|playback|preferences|alerts|adding-to-library)$/.test(route)) ||
  librarySections.some(item => !item.everyone && route === `/library/${item.id}`);

export function destinationFor(route: string, administrator: boolean): Destination {
  if (route === "/settings/alerts" && !administrator) return { ...preferencesDestination, label: "Alerts" };
  if (route === "/report") return reportDestination;
  return (
    [...destinations, preferencesDestination].find(item =>
      item.href === "#/" ? route === "/" : route.startsWith(item.prefix ?? item.href.slice(1)),
    ) ?? destinations[0]
  );
}

/** Pages that share one view, such as every settings page, share its key. */
export const viewKey = (route: string) =>
  route.startsWith("/settings") ? "/settings" : route.startsWith("/integrations") ? "/integrations" : route;

export function importView(route: string) {
  if (route === "/") return import("$lib/components/HomeView.svelte");
  if (route === "/library/import") return import("$lib/components/ImportView.svelte");
  if (route === "/library/playlists") return import("$lib/components/PlaylistsView.svelte");
  if (route === "/library/mappings") return import("$lib/components/MatchesView.svelte");
  if (route === "/library/kept") return import("$lib/components/KeptSongsView.svelte");
  if (route === "/library/to-library") return import("$lib/components/LibraryPromotionsView.svelte");
  if (route === "/library/wanted") return import("$lib/components/WantedView.svelte");
  if (route === "/library/duplicates") return import("$lib/components/LibraryDuplicatesView.svelte");
  if (route === "/library/damaged") return import("$lib/components/LibraryDamagedFilesView.svelte");
  if (route === "/library/replace") return import("$lib/components/LibraryReplaceView.svelte");
  if (route === "/library/lyrics-and-covers") return import("$lib/components/LibraryLyricsAndCoversView.svelte");
  if (route === "/library/better-copies" && BETTER_COPIES_OFFERED)
    return import("$lib/components/LibraryBetterCopiesView.svelte");
  if (route === "/library/smart") return import("$lib/components/SmartPlaylistsView.svelte");
  if (route === "/library/cached") return import("$lib/components/DownloadsView.svelte");
  if (route === "/activity") return import("$lib/components/EventLogView.svelte");
  if (route === "/report") return import("$lib/components/ProblemReportView.svelte");
  if (route === "/for-you") return import("$lib/components/IntelligenceView.svelte");
  if (route.startsWith("/integrations")) return import("$lib/components/IntegrationsView.svelte");
  if (route.startsWith("/settings")) return import("$lib/components/SettingsView.svelte");
}

/** Read by the page an address opens, each part only where it is needed: a view starts over when one it was given changes. */
type PageState = {
  readonly administrator: boolean;
  readonly session: Session | null;
  readonly query: URLSearchParams;
  readonly onboardingState: OnboardingState | null;
  onOpenSetup: () => Promise<void>;
  onSetupChanged: (value: OnboardingState) => void;
};

/** What a page's view is given: who is reading, and what its address points at. */
export function viewProps(route: string, state: PageState): Record<string, unknown> {
  const administrator = state.administrator;
  const asked = (name: string) => state.query.get(name) ?? "";
  const currentUserId = () => state.session?.user?.allstarrUserId ?? "";
  const listenerId = () => state.session?.user?.allstarrUserId ?? state.session?.user?.id ?? "";
  const [, , section = "", detail = ""] = route.split("/");

  switch (route) {
    case "/":
    case "/library/kept":
    case "/library/smart":
      return { administrator };
    case "/library/cached":
      return { storage: "cache" };
    case "/library/import":
      return { initialAccount: asked("account"), initialRun: asked("run"), currentUserId: listenerId(), administrator };
    case "/library/playlists":
      return { initialId: asked("playlist"), currentUserId: currentUserId(), administrator };
    case "/library/mappings":
      return {
        initialSearch: asked("search"),
        initialReview: asked("review"),
        initialArtist: asked("artist"),
        initialAlbum: asked("album"),
        backend: state.session?.backend ?? "",
        view: asked("view"),
        administrator,
      };
    case "/library/to-library":
      return {
        initialRun: asked("run"),
        initialRequest: asked("request"),
        initialRecording: asked("recording"),
        administrator,
      };
    case "/library/wanted":
      return { administrator, currentUserId: listenerId() };
    case "/for-you":
      return {
        initialSection: state.query.get("section") ?? "for-you",
        administrator,
        initialMix: asked("mix"),
        initialImport: asked("import") === "1",
        initialRelease: asked("release"),
        listenerId: listenerId(),
        listenerName: state.session?.user?.name ?? "",
      };
    case "/activity":
      return {
        administrator,
        currentUserId: currentUserId(),
        initialView: state.query.get("view") ?? "events",
        initialReportId: asked("report"),
        initialJobId: asked("job"),
      };
    case "/report":
      return { query: state.query, administrator };
  }
  if (route.startsWith("/integrations"))
    return {
      section: section || "services",
      backend: state.session?.backend ?? "",
      currentUserId: currentUserId(),
      administrator,
      initialSource: asked("source"),
      initialSection: state.query.get("section") ?? "data",
      initialConnect: asked("connect") === "1",
      serviceId: section === "services" ? decodeURIComponent(detail) : "",
      from: asked("from"),
      focusAccount: asked("account"),
    };
  if (route.startsWith("/settings"))
    return {
      section,
      initialPanel: asked("provider"),
      administrator,
      backend: state.session?.backend,
      onOpenSetup: state.onOpenSetup,
      onboardingState: state.onboardingState,
      onSetupChanged: state.onSetupChanged,
    };
  return {};
}

<script lang="ts">
  import { Button } from "$lib/components/ui/button";
  import { onMount, type Component } from "svelte";
  import { page } from "$app/state";
  import { goto } from "$app/navigation";
  import { auth, onboarding } from "$lib/access-api";
  import type { OnboardingState, Session } from "$lib/api";
  import { adminUrl } from "$lib/admin-url";
  import { ApiError, signInRefused } from "$lib/api-client";
  import { adminOidc, type OidcStatus } from "$lib/admin-oidc";
  import { liveUpdates } from "$lib/live-updates.svelte";
  import { toast } from "$lib/toasts";
  import { BETTER_COPIES_OFFERED } from "$lib/library-better-copies";
  import { slideIndicator } from "$lib/slide-indicator";
  import RouteError from "$lib/components/RouteError.svelte";
  import AppMark from "$lib/components/patterns/AppMark.svelte";
  import UiIcon from "$lib/components/UiIcon.svelte";
  import { Dialog } from "$lib/components/ui/dialog";
  import type NoticePiece from "$lib/components/patterns/Notice.svelte";
  import type EmptyStatePiece from "$lib/components/patterns/EmptyState.svelte";
  import type PageHeaderPiece from "$lib/components/patterns/PageHeader.svelte";
  import type RowsSkeletonPiece from "$lib/components/patterns/RowsSkeleton.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import { applyThemeMode, onThemeModeChange, readThemeMode, saveThemeMode, type ThemeMode } from "$lib/theme";
  import { Monitor, Moon, PanelLeftClose, PanelLeftOpen, Sun, X } from "@lucide/svelte";

  const destinations = [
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
    { href: "#/report", label: "Report a problem", mobileLabel: "Report", icon: "report", mobile: false },
  ];
  const preferencesDestination: (typeof destinations)[number] = {
    href: "#/settings/listening",
    label: "Listening settings",
    mobileLabel: "Listening",
    icon: "headphones",
    mobile: false,
  };
  const allLibrarySections = [
    { id: "playlists", label: "Playlists", href: "#/library/playlists" },
    { id: "smart", label: "Smart playlists", href: "#/library/smart" },
    { id: "mappings", label: "Matches", href: "#/library/matches" },
    { id: "cached", label: "Cached", href: "#/library/cached" },
    { id: "kept", label: "Kept", href: "#/library/kept" },
    { id: "to-library", label: "To library", href: "#/library/to-library" },
    { id: "duplicates", label: "Duplicates", href: "#/library/duplicates" },
    { id: "damaged", label: "Damaged", href: "#/library/damaged" },
    { id: "lyrics-and-covers", label: "Lyrics and covers", href: "#/library/lyrics-and-covers" },
    { id: "better-copies", label: "Better copies", href: "#/library/better-copies" },
    { id: "wanted", label: "Wanted", href: "#/library/wanted" },
    { id: "import", label: "Move your music", href: "#/library/import" },
  ].filter(item => BETTER_COPIES_OFFERED || item.id !== "better-copies");
  const bootMessages = ["Checking your session", "Loading account access", "Preparing your music control center"];

  let session = $state<Session | null>(null);
  let oidc = $state<OidcStatus>({ enabled: false });
  let loading = $state(true);
  let bootstrapFailed = $state(false);
  let bootMessageIndex = $state(0);
  let error = $state("");
  let username = $state("");
  let password = $state("");
  let rememberMe = $state(true);
  let managePlaylists = $state(false);
  let authBusy = $state(false);
  let authError = $state("");
  let avatarFailed = $state(false);
  let onboardingState = $state<OnboardingState | null>(null);
  let onboardingError = $state("");
  let BackendSetupPanel = $state<Component<any>>();
  // Shown to administrators on Home and Settings only, so it stays out of the first download.
  let BackendAccessWarning = $state<Component<any>>();
  let sidebarSlim = $state(false);
  let mobileMenuOpen = $state(false);
  let SignInView = $state<Component<any>>(),
    signInLoadError = $state(false);
  async function loadSignIn() {
    signInLoadError = false;
    try {
      SignInView = (await import("$lib/components/SignInView.svelte")).default;
    } catch {
      signInLoadError = true;
    }
  }
  $effect(() => {
    if (
      !loading &&
      session?.backendConfigured !== false &&
      (!session?.authenticated || oidc.linkPending) &&
      !SignInView &&
      !signInLoadError
    )
      void loadSignIn();
  });
  let mobileMenuTrigger = $state<HTMLButtonElement>();
  let sidebarExpander = $state<HTMLButtonElement>();
  let themeMode = $state<ThemeMode>("system");
  let ActiveView = $state<Component<any>>();
  // Shared pieces that only some screens show load just after start-up, so they stay out of the first download.
  let Notice = $state<typeof NoticePiece>();
  let RowsSkeleton = $state<typeof RowsSkeletonPiece>();
  let EmptyState = $state<typeof EmptyStatePiece>();
  let PageHeader = $state<typeof PageHeaderPiece>();
  let LibraryNavigation = $state<Component<any>>();
  $effect(() => {
    if (route.startsWith("/library/") && !LibraryNavigation)
      void import("$lib/components/SegmentedNav.svelte")
        .then(module => {
          LibraryNavigation = module.default;
        })
        .catch(() => {
          toast.error("Library navigation could not be loaded. Reload to try again.");
        });
  });
  let loadedRoute = $state("");
  let loadedViewKey = $state("");
  let viewError = $state("");
  let viewRequest = 0;

  $effect(() => {
    if (!session?.authenticated) toast.clear();
  });

  const administrator = $derived(session?.user?.isAdministrator === true);
  const navigationDestinations = destinations;
  const mobileDestinations = $derived(navigationDestinations.filter(item => item.mobile));
  const moreDestinations = $derived([
    preferencesDestination,
    ...["#/sources/services", ...(administrator ? ["#/settings"] : []), "#/report"]
      .map(href => navigationDestinations.find(item => item.href === href)!)
      .filter(Boolean),
  ]);
  const librarySections = $derived(
    administrator
      ? allLibrarySections
      : allLibrarySections.filter(
          item =>
            item.id === "playlists" ||
            item.id === "smart" ||
            item.id === "mappings" ||
            item.id === "to-library" ||
            item.id === "better-copies" ||
            item.id === "wanted" ||
            item.id === "import",
        ),
  );

  // Addresses read like the labels people see; the older ones still open the same pages.
  function currentRoute(path: string): string {
    if (path === "/library/matches") return "/library/mappings";
    // What a music app needs to sign in sits with the rest of a person's settings.
    if (path === "/connect" || path === "/getting-started")
      return administrator ? "/settings/apps" : "/settings/listening";
    if (path.startsWith("/sources/")) return currentRoute("/integrations/" + path.slice("/sources/".length));
    if (path === "/intelligence") return "/for-you";
    if (path === "/home") return "/";
    if (["/library", "/library/link", "/library/injected", "/library/external"].includes(path)) {
      return "/library/playlists";
    }
    if (["/library/missing", "/library/migration"].includes(path)) return "/library/mappings";
    if (path === "/sources") return "/integrations/services";
    if (path === "/preferences") return "/settings/listening";
    if (path === "/settings/accounts") return "/integrations/accounts";
    if (path === "/settings/extensions") return "/integrations/services";
    if (["/settings/routing", "/integrations/routing"].includes(path)) return "/settings/sources";
    if (path === "/integrations/extensions") return "/integrations/services";
    return path;
  }

  const route = $derived(currentRoute(`/${page.params.path ?? ""}`));
  const forbiddenRoute = $derived(
    !administrator &&
      ((route.startsWith("/settings") &&
        ![
          "/settings",
          "/settings/listening",
          "/settings/appearance",
          "/settings/adding",
          "/settings/playback",
          "/settings/preferences",
          "/settings/alerts",
          "/settings/adding-to-library",
        ].includes(route)) ||
        route === "/library/cached" ||
        route === "/library/kept" ||
        route === "/library/duplicates" ||
        route === "/library/damaged" ||
        route === "/library/lyrics-and-covers"),
  );
  $effect(() => {
    if (session?.authenticated && page.params.path === "intelligence") {
      const query = new URLSearchParams(page.url.hash.split("?", 2)[1] ?? "");
      const old = query.get("section");
      if (old === "stats") query.set("section", "recap");
      if (old === "sounds" || old === "for-you") query.delete("section");
      void goto(`#/for-you${query.size ? `?${query}` : ""}`, { replaceState: true, keepFocus: true, noScroll: true });
    }
  });
  const routeQuery = $derived(new URLSearchParams(page.url.hash.split("?", 2)[1] ?? ""));
  // Activity's event log was called History; its old address opens Events.
  $effect(() => {
    if (session?.authenticated && route === "/activity" && routeQuery.get("view") === "history") {
      const query = new URLSearchParams(routeQuery);
      query.set("view", "events");
      void goto(`#/activity?${query}`, { replaceState: true, keepFocus: true, noScroll: true });
    }
  });
  const activeDestination = $derived(
    route === "/settings/alerts" && !administrator
      ? { ...preferencesDestination, label: "Alerts" }
      : route === "/report"
        ? { href: "#/report", label: "Report a problem", mobileLabel: "Report", icon: "report", mobile: false }
        : ([...navigationDestinations, ...destinations, preferencesDestination].find(item =>
            item.href === "#/" ? route === "/" : route.startsWith(item.prefix ?? item.href.slice(1)),
          ) ?? destinations[0]),
  );
  const moreDestinationActive = $derived(!activeDestination.mobile);
  const nextTheme = $derived<ThemeMode>(themeMode === "system" ? "light" : themeMode === "light" ? "dark" : "system");
  const ThemeIcon = $derived(themeMode === "system" ? Monitor : themeMode === "light" ? Sun : Moon);
  const initials = $derived(
    session?.user?.name
      ?.split(/\s+/)
      .map(part => part[0])
      .join("")
      .slice(0, 2)
      .toUpperCase() ?? "?",
  );
  const activeProps = $derived(
    route === "/"
      ? { administrator }
      : route === "/preferences"
        ? { administrator }
        : route === "/library/import"
          ? {
              initialAccount: routeQuery.get("account") ?? "",
              initialRun: routeQuery.get("run") ?? "",
              currentUserId: session?.user?.allstarrUserId ?? session?.user?.id ?? "",
              administrator,
            }
          : route === "/library/playlists"
            ? {
                initialId: routeQuery.get("playlist") ?? "",
                currentUserId: session?.user?.allstarrUserId ?? "",
                administrator,
              }
            : route === "/library/mappings"
              ? {
                  initialSearch: routeQuery.get("search") ?? "",
                  initialReview: routeQuery.get("review") ?? "",
                  initialArtist: routeQuery.get("artist") ?? "",
                  initialAlbum: routeQuery.get("album") ?? "",
                  backend: session?.backend ?? "",
                  view: routeQuery.get("view") ?? "",
                  administrator,
                }
              : route === "/library/kept"
                ? { administrator }
                : route === "/library/cached"
                  ? { storage: "cache" }
                  : route === "/library/to-library"
                    ? {
                        initialRun: routeQuery.get("run") ?? "",
                        initialRequest: routeQuery.get("request") ?? "",
                        initialRecording: routeQuery.get("recording") ?? "",
                        administrator,
                      }
                    : route === "/library/wanted"
                      ? { administrator, currentUserId: session?.user?.allstarrUserId ?? session?.user?.id ?? "" }
                      : route === "/library/smart"
                        ? { administrator }
                        : route === "/for-you"
                          ? {
                              initialSection: routeQuery.get("section") ?? "for-you",
                              administrator,
                              initialMix: routeQuery.get("mix") ?? "",
                              initialImport: routeQuery.get("import") === "1",
                              initialRelease: routeQuery.get("release") ?? "",
                              listenerId: session?.user?.allstarrUserId ?? session?.user?.id ?? "",
                              listenerName: session?.user?.name ?? "",
                            }
                          : route.startsWith("/integrations")
                            ? {
                                section: route.split("/")[2] || "services",
                                backend: session?.backend ?? "",
                                currentUserId: session?.user?.allstarrUserId ?? "",
                                administrator,
                                initialSource: routeQuery.get("source") ?? "",
                                initialSection: routeQuery.get("section") ?? "data",
                                initialConnect: routeQuery.get("connect") === "1",
                                serviceId:
                                  route.split("/")[2] === "services"
                                    ? decodeURIComponent(route.split("/")[3] ?? "")
                                    : "",
                                from: routeQuery.get("from") ?? "",
                                focusAccount: routeQuery.get("account") ?? "",
                              }
                            : route.startsWith("/settings")
                              ? {
                                  section: route.split("/")[2] ?? "",
                                  initialPanel: routeQuery.get("provider") ?? "",
                                  administrator,
                                  backend: session?.backend,
                                  onOpenSetup: reopenSetup,
                                  onboardingState,
                                  onSetupChanged: (value: OnboardingState) => {
                                    onboardingState = value;
                                  },
                                }
                              : route === "/activity"
                                ? {
                                    administrator,
                                    currentUserId: session?.user?.allstarrUserId ?? "",
                                    initialView: routeQuery.get("view") ?? "events",
                                    initialReportId: routeQuery.get("report") ?? "",
                                    initialJobId: routeQuery.get("job") ?? "",
                                  }
                                : route === "/report"
                                  ? { query: routeQuery, administrator }
                                  : {},
  );

  async function loadOnboarding(current: Session) {
    onboardingState = null;
    onboardingError = "";
    if (!current.user?.isAdministrator) return;
    try {
      onboardingState = await onboarding.status();
      // Setup opens by itself once per browser session, from Home: a reload or a bookmarked page stays where it is.
      if (
        onboardingState.shouldRedirectToSetup &&
        route === "/" &&
        sessionStorage.getItem("allstarr.setup.opened") !== "1"
      ) {
        sessionStorage.setItem("allstarr.setup.opened", "1");
        window.location.hash = "#/settings/setup";
      }
    } catch (cause) {
      onboardingError = cause instanceof Error ? cause.message : "Setup status is unavailable.";
    }
  }

  async function reopenSetup() {
    if (!session?.user?.isAdministrator) return;
    try {
      onboardingState = await onboarding.reopen();
      window.location.hash = "#/settings/setup";
      onboardingError = "";
    } catch (cause) {
      onboardingError = cause instanceof Error ? cause.message : "Setup could not be reopened.";
    }
  }

  function cycleTheme() {
    themeMode = nextTheme;
    saveThemeMode(themeMode);
  }

  // Opening a page feels instant when its code starts loading on hover.
  function prefetch(href: string) {
    const load = viewLoader(currentRoute(href.slice(1).split("?")[0]));
    if (load) void unasked<unknown>(load).catch(() => {});
  }

  const viewLoads = new Map<string, NonNullable<ReturnType<typeof importView>>>();
  function viewLoader(path: string) {
    if (forbiddenRoute) return;
    const key = viewKey(path);
    const cached = viewLoads.get(key);
    if (cached) return cached;
    const pending = importView(path);
    if (pending) {
      viewLoads.set(key, pending);
      void pending.catch(() => viewLoads.delete(key));
    }
    return pending;
  }

  function importView(path: string) {
    if (path === "/") return import("$lib/components/HomeView.svelte");
    if (path === "/library/import") return import("$lib/components/ImportView.svelte");
    if (path === "/library/playlists") return import("$lib/components/PlaylistsView.svelte");
    if (path === "/library/mappings") return import("$lib/components/MatchesView.svelte");
    if (path === "/library/kept") return import("$lib/components/KeptSongsView.svelte");
    if (path === "/library/to-library") return import("$lib/components/LibraryPromotionsView.svelte");
    if (path === "/library/wanted") return import("$lib/components/WantedView.svelte");
    if (path === "/library/duplicates") return import("$lib/components/LibraryDuplicatesView.svelte");
    if (path === "/library/damaged") return import("$lib/components/LibraryDamagedFilesView.svelte");
    if (path === "/library/lyrics-and-covers") return import("$lib/components/LibraryLyricsAndCoversView.svelte");
    if (path === "/library/better-copies" && BETTER_COPIES_OFFERED)
      return import("$lib/components/LibraryBetterCopiesView.svelte");
    if (path === "/library/smart") return import("$lib/components/SmartPlaylistsView.svelte");
    if (path === "/library/cached") {
      return import("$lib/components/DownloadsView.svelte");
    }
    if (path === "/activity") return import("$lib/components/EventLogView.svelte");
    if (path === "/preferences") return import("$lib/components/ListeningPreferencesView.svelte");
    if (path === "/report") return import("$lib/components/ProblemReportView.svelte");
    if (path === "/for-you") return import("$lib/components/IntelligenceView.svelte");
    if (path.startsWith("/integrations")) return import("$lib/components/IntegrationsView.svelte");
    if (path.startsWith("/settings")) return import("$lib/components/SettingsView.svelte");
  }

  const viewKey = (path: string) =>
    path.startsWith("/settings") ? "/settings" : path.startsWith("/integrations") ? "/integrations" : path;

  $effect(() => {
    route;
    mobileMenuOpen = false;
  });

  $effect(() => {
    const path = route;
    administrator;
    if (forbiddenRoute) {
      viewRequest++;
      ActiveView = undefined;
      loadedViewKey = "";
      loadedRoute = path;
      viewError = "";
      return;
    }
    const loader = viewLoader(path);
    const key = viewKey(path);
    if (ActiveView && loadedViewKey === key) {
      loadedRoute = path;
      return;
    }
    const request = ++viewRequest;
    ActiveView = undefined;
    loadedRoute = loader ? "" : path;
    viewError = "";

    void loader
      ?.then(({ default: view }) => {
        if (request === viewRequest) {
          ActiveView = view;
          loadedViewKey = key;
          loadedRoute = path;
          try {
            sessionStorage.removeItem(updateReloadKey);
          } catch {
            /* Browser storage is optional. */
          }
        }
      })
      .catch(cause => {
        // A refused sign-in isn't a replaced release: reloading would only lose the way back in.
        const refused = cause instanceof ApiError && cause.status === 401;
        if (request === viewRequest && (refused || !reloadOnce())) {
          viewError = cause instanceof Error ? cause.message : "This view could not be loaded.";
          loadedRoute = path;
        }
      });
  });

  const showsBackendAccess = $derived(administrator && (route === "/" || route.startsWith("/settings")));
  $effect(() => {
    if (showsBackendAccess && !BackendAccessWarning) {
      void import("$lib/components/BackendAccessWarning.svelte").then(
        ({ default: warning }) => (BackendAccessWarning = warning),
        () => {},
      );
    }
  });

  $effect(() => {
    if (session?.backendConfigured === false && !BackendSetupPanel) {
      void import("$lib/components/BackendSetupPanel.svelte").then(({ default: panel }) => (BackendSetupPanel = panel));
    }
  });

  $effect(() => {
    if (!loading) return;
    const timer = window.setInterval(() => {
      bootMessageIndex = (bootMessageIndex + 1) % bootMessages.length;
    }, 1_400);
    return () => window.clearInterval(timer);
  });

  async function bootstrap() {
    loading = true;
    bootstrapFailed = false;
    error = "";
    bootMessageIndex = 0;
    try {
      const current = (session = await auth.session());
      // Sign-in options and setup status don't depend on each other, so the first screen waits for one round trip, not two.
      [oidc] = await Promise.all([
        adminOidc.status().catch(() => ({ enabled: false })),
        current.authenticated ? loadOnboarding(current) : Promise.resolve(),
      ]);
      if (new URLSearchParams(window.location.search).get("oidc") === "failed") {
        error =
          oidc.passwordSignIn === false
            ? "SSO sign-in failed. Try again."
            : "SSO sign-in failed. Try again, or use your media-server account.";
      }
      if (current.authenticated) {
        liveUpdates.connect(current.user?.isAdministrator ?? false);
        returnToPlace();
      }
    } catch (cause) {
      bootstrapFailed = true;
      error = cause instanceof Error ? cause.message : "Allstarr is unavailable.";
    } finally {
      loading = false;
    }
  }

  // A sign-in can run out while the page stays open. Allstarr then refuses every request, so the page goes back to signing
  // in: straight to single sign-on when that is how this person came in (it returns by itself while they are still signed
  // in there), and to the sign-in screen otherwise. A refusal for another reason leaves the page as it is.
  const placeKey = "allstarr.sign-in.place",
    ssoAgainKey = "allstarr.sign-in.sso-again";
  let checkingSignIn = false;
  async function signInEnded() {
    if (checkingSignIn || !session?.authenticated) return;
    checkingSignIn = true;
    try {
      const current = await auth.session();
      if (current.authenticated) return;
      const cameBySso = oidc.signedInWithSso === true;
      liveUpdates.close();
      onboardingState = null;
      oidc = await adminOidc.status().catch(() => ({ enabled: false }));
      const ssoAgain = oidc.enabled && oidc.loginUrl && (cameBySso || oidc.passwordSignIn === false);
      try {
        if (window.location.hash.length > 2) sessionStorage.setItem(placeKey, window.location.hash);
        // Not twice in a row: when coming back signed in doesn't hold, the sign-in screen is shown instead of going round.
        if (ssoAgain && Date.now() - Number(sessionStorage.getItem(ssoAgainKey)) > 60_000) {
          sessionStorage.setItem(ssoAgainKey, String(Date.now()));
          window.location.assign(adminUrl(oidc.loginUrl!));
          return;
        }
      } catch {
        /* without storage the sign-in screen is the way back */
      }
      error = "Your sign-in ended. Sign in again to continue.";
      session = current;
    } catch {
      /* Allstarr didn't answer; the views report that themselves */
    } finally {
      checkingSignIn = false;
    }
  }
  // Single sign-on comes back to the dashboard's first page, so the page that was open is put back.
  function returnToPlace() {
    try {
      const place = sessionStorage.getItem(placeKey);
      sessionStorage.removeItem(placeKey);
      if (place?.startsWith("#/") && window.location.hash.length <= 2)
        void goto(place, { replaceState: true, keepFocus: true, noScroll: true });
    } catch {
      /* storage can be unavailable; they stay on Home */
    }
  }

  // A release replaces the page's files while it stays open, so the next view asks for files that are gone. Reloading
  // once picks up the new release; the saved flag keeps a lasting failure from reloading again and again.
  const updateReloadKey = "allstarr.reloaded-for-update";
  function reloadOnce() {
    try {
      if (sessionStorage.getItem(updateReloadKey)) return false;
      sessionStorage.setItem(updateReloadKey, "1");
    } catch {
      return false;
    }
    location.reload();
    return true;
  }

  // Code that loads ahead of time, or only for decoration. When it is gone nothing is missing yet, so the page stays,
  // with whatever is open or typed in it.
  let unaskedLoads = 0;
  function unasked<T>(load: Promise<T>) {
    unaskedLoads++;
    return load.finally(() => unaskedLoads--);
  }

  function reloadForUpdate(event: Event) {
    if (unaskedLoads === 0 && reloadOnce()) event.preventDefault();
  }

  onMount(() => {
    window.addEventListener("vite:preloadError", reloadForUpdate);
    window.addEventListener(signInRefused, signInEnded);
    const compactSidebar = matchMedia("(min-width: 761px) and (max-width: 900px)");
    const mobileNavigation = matchMedia("(max-width: 760px)");
    const colorScheme = matchMedia("(prefers-color-scheme: dark)");
    themeMode = readThemeMode();
    const applySidebarBreakpoint = () => {
      sidebarSlim = compactSidebar.matches;
    };
    const closeDesktopMenu = () => {
      if (!mobileNavigation.matches) mobileMenuOpen = false;
    };
    const applySystemTheme = () => {
      if (themeMode === "system") applyThemeMode(themeMode);
    };
    const unsubscribeTheme = onThemeModeChange(mode => {
      themeMode = mode;
    });
    applySidebarBreakpoint();
    applyThemeMode(themeMode);
    compactSidebar.addEventListener("change", applySidebarBreakpoint);
    mobileNavigation.addEventListener("change", closeDesktopMenu);
    colorScheme.addEventListener("change", applySystemTheme);

    void bootstrap();
    void import("$lib/components/patterns/Notice.svelte").then(
      module => (Notice = module.default),
      () => {},
    );
    void import("$lib/components/patterns/RowsSkeleton.svelte").then(
      module => (RowsSkeleton = module.default),
      () => {},
    );
    void import("$lib/components/patterns/EmptyState.svelte").then(
      module => (EmptyState = module.default),
      () => {},
    );
    void import("$lib/components/patterns/PageHeader.svelte").then(
      module => (PageHeader = module.default),
      () => {},
    );
    let mounted = true;
    let removeRipple: (() => void) | undefined;
    void unasked(import("$lib/ripple"))
      .then(({ installRipple }) => {
        if (mounted) removeRipple = installRipple();
      })
      .catch(() => {});

    return () => {
      window.removeEventListener("vite:preloadError", reloadForUpdate);
      window.removeEventListener(signInRefused, signInEnded);
      mounted = false;
      removeRipple?.();
      compactSidebar.removeEventListener("change", applySidebarBreakpoint);
      mobileNavigation.removeEventListener("change", closeDesktopMenu);
      colorScheme.removeEventListener("change", applySystemTheme);
      unsubscribeTheme();
      liveUpdates.close();
    };
  });

  async function login() {
    if (authBusy) return;
    authBusy = true;
    error = "";
    try {
      session = oidc.linkPending
        ? await adminOidc.link(username, password, rememberMe, oidc.csrfToken ?? "", managePlaylists)
        : await auth.login(username, password, rememberMe, managePlaylists);
      oidc = await adminOidc.status().catch(() => ({ enabled: false }));
      avatarFailed = false;
      password = "";
      managePlaylists = false;
      await loadOnboarding(session);
      liveUpdates.connect(session.user?.isAdministrator ?? false);
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Sign in failed.";
    } finally {
      authBusy = false;
    }
  }

  async function logout() {
    if (authBusy) return;
    authBusy = true;
    authError = "";
    try {
      await auth.logout();
      liveUpdates.close();
      onboardingState = null;
      session = await auth.session();
      oidc = await adminOidc.status().catch(() => ({ enabled: false }));
    } catch (cause) {
      authError = cause instanceof Error ? cause.message : "You are still signed in. Try again.";
    } finally {
      authBusy = false;
    }
  }

  async function cancelSsoLink() {
    if (authBusy) return;
    authBusy = true;
    try {
      await adminOidc.cancel(oidc.csrfToken ?? "");
      oidc = await adminOidc.status();
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Could not cancel SSO linking.";
    } finally {
      authBusy = false;
    }
  }
  // Home's setup banner: after an automatic upgrade, the import's result until it is looked at; otherwise how far setup got.
  const setupImportPending = $derived(
    Boolean(
      onboardingState?.migration?.needsReview ||
      (onboardingState?.migration?.completed &&
        (onboardingState.steps ?? []).some(step => step.id === "legacy-environment" && step.state === "pending")),
    ),
  );
  // The shell stays out of the activity helpers so they don't join the first download.
  const importedOn = $derived(
    onboardingState?.migration?.lastAppliedAt
      ? new Date(onboardingState.migration.lastAppliedAt).toLocaleDateString(undefined, {
          day: "numeric",
          month: "long",
        })
      : "",
  );
  const setupStarted = $derived(
    (onboardingState?.steps ?? []).some(step => step.state !== "pending" && step.id !== "backend-identity"),
  );
</script>

<svelte:head>
  <!-- Before sign-in no destination is open, so the tab names the page that is: setup or sign-in. -->
  <title
    >{session?.backendConfigured === false
      ? "Set up"
      : session && (!session.authenticated || oidc.linkPending)
        ? "Sign in"
        : activeDestination.label} · Allstarr</title
  >
  <meta name="description" content="Provider-neutral music streaming and playlist management." />
</svelte:head>

{#if loading}
  <main class="signal-boot" aria-busy="true">
    <div class="signal-boot-grid" aria-hidden="true"></div>
    <div class="signal-boot-console">
      <div class="signal-boot-mark" aria-hidden="true">
        <span class="signal-boot-core">A</span>
        <span class="signal-boot-orbit"></span>
        <span class="signal-boot-pulse"></span>
      </div>
      <p class="signal-boot-eyebrow">Allstarr signal boot</p>
      <h1>Bringing your music universe online</h1>
      <div class="signal-boot-meter" aria-hidden="true">
        {#each Array(9) as _}<span></span>{/each}
      </div>
      <p class="signal-boot-status" aria-hidden="true">{bootMessages[bootMessageIndex]}</p>
      <small aria-hidden="true">Providers · Library · Playback</small>
      <p class="sr-only" role="status">Loading Allstarr. Preparing your music control center.</p>
    </div>
  </main>
{:else if bootstrapFailed}
  <main class="grid min-h-screen place-items-center p-6">
    <section class="panel bootstrap-error w-full max-w-sm p-6 sm:p-8" aria-labelledby="bootstrap-error-title">
      <AppMark class="mb-6" />
      <h1 id="bootstrap-error-title" class="mt-2 text-3xl font-semibold tracking-tight">Allstarr could not start.</h1>
      {#if Notice}<Notice tone="error" urgent class="mt-4">{error}</Notice>
      {:else}<p class="mt-4 text-sm" role="alert">{error}</p>{/if}
      <Button class="mt-6 w-full" onclick={() => void bootstrap()}>Try again</Button>
    </section>
  </main>
{:else if session?.backendConfigured === false}
  {#if BackendSetupPanel}<BackendSetupPanel onReady={bootstrap} />{/if}
{:else if !session?.authenticated || oidc.linkPending}
  {#if SignInView}<SignInView
      backend={session?.backend ?? "media server"}
      {oidc}
      bind:username
      bind:password
      bind:rememberMe
      bind:managePlaylists
      busy={authBusy}
      {error}
      onlogin={login}
      oncancel={cancelSsoLink}
    />
  {:else if signInLoadError}<main class="grid min-h-screen place-items-center p-6">
      <div class="w-full max-w-md">
        <RouteError
          eyebrow="Sign in unavailable"
          title="The sign-in form could not be loaded."
          message="Try loading the form again."
          onRetry={loadSignIn}
        />
      </div>
    </main>
  {:else}<main class="grid min-h-screen place-items-center p-6" aria-busy="true" aria-label="Loading sign in">
      <InlineLoading label="Loading sign in" />
    </main>{/if}
{:else}
  <a class="skip-link" href="#main-workspace">Skip to main content</a>
  <div class="app-shell" class:slim={sidebarSlim}>
    <aside class="sidebar">
      <a class="brand" href="#/" aria-label="Allstarr home">
        <AppMark size={32} />
        <span>
          <strong>Allstarr</strong>
          <small>{session.backend}</small>
        </span>
      </a>
      <button
        class="sidebar-expander"
        bind:this={sidebarExpander}
        type="button"
        aria-label={sidebarSlim ? "Expand sidebar" : "Collapse sidebar"}
        aria-expanded={!sidebarSlim}
        onclick={() => (sidebarSlim = !sidebarSlim)}
      >
        {#if sidebarSlim}<PanelLeftOpen class="menu-icon" size={20} aria-hidden="true" />
        {:else}<PanelLeftClose class="menu-icon" size={20} aria-hidden="true" />{/if}
      </button>

      <nav class="desktop-navigation" aria-label="Primary" use:slideIndicator={"a.active"}>
        {#each [destinations.filter(item => item.href !== "#/report"), destinations.filter(item => item.href === "#/report")] as group, index}
          <div class="navigation-group" role="group" aria-label={index === 0 ? "Main destinations" : "Help"}>
            {#each group as destination}
              {@const active =
                activeDestination.href === destination.href ||
                (destination.href === "#/settings" && (route === "/preferences" || route.startsWith("/settings")))}
              <a
                href={destination.href}
                onpointerenter={() => prefetch(destination.href)}
                onfocus={() => prefetch(destination.href)}
                class:active
                aria-current={active ? "page" : undefined}
              >
                <span class="nav-icon"><UiIcon name={destination.icon} /></span>
                <span class="nav-label">{destination.label}</span>
              </a>
            {/each}
          </div>
        {/each}
      </nav>

      <nav class="mobile-navigation" aria-label="Primary">
        {#each mobileDestinations as destination}
          <a
            href={destination.href}
            class:active={activeDestination.href === destination.href}
            aria-current={activeDestination.href === destination.href ? "page" : undefined}
          >
            <span class="nav-icon"><UiIcon name={destination.icon} /></span>
            <span class="nav-label">{destination.mobileLabel}</span>
          </a>
        {/each}
        <button
          type="button"
          class:active={moreDestinationActive}
          aria-label="More destinations"
          bind:this={mobileMenuTrigger}
          aria-pressed={moreDestinationActive}
          aria-haspopup="dialog"
          aria-expanded={mobileMenuOpen}
          onclick={() => (mobileMenuOpen = true)}
        >
          <span class="nav-icon"><UiIcon name="more" /></span>
          <span class="nav-label">More</span>
        </button>
      </nav>

      <div class="profile">
        <span class="avatar" aria-hidden="true">
          {#if session.user?.avatarUrl && !avatarFailed}
            <img
              src={adminUrl(session.user.avatarUrl)}
              alt=""
              onerror={() => {
                avatarFailed = true;
              }}
            />
          {:else}
            <span>{initials}</span>
          {/if}
        </span>
        <div class="min-w-0">
          <a
            class="block min-w-0 text-inherit no-underline"
            href="#/settings/listening"
            aria-label="Your listening settings"
            aria-current={route === "/settings/listening" ? "page" : undefined}
            title={session.user?.name}
          >
            <strong>{session.user?.name}</strong>
            <small>{administrator ? "Administrator" : "Listener"}</small>
          </a>
        </div>
        <button
          class="icon-button"
          type="button"
          disabled={authBusy}
          onclick={() => void logout()}
          aria-label={authBusy ? "Signing out" : "Sign out"}
        >
          <UiIcon name="logout" />
        </button>
      </div>
    </aside>

    <main class="workspace" id="main-workspace">
      <header class="workspace-header">
        <div class="workspace-title">
          <h1>{activeDestination.label}</h1>
        </div>
        <div class="flex items-center gap-2">
          <div
            class="live-state"
            data-state={liveUpdates.state.status}
            role="status"
            aria-label={`Live updates ${liveUpdates.state.status}`}
          >
            <span aria-hidden="true"></span>
            {liveUpdates.state.status[0].toUpperCase() + liveUpdates.state.status.slice(1)}
          </div>
        </div>
      </header>

      {#if route.startsWith("/library/") && !forbiddenRoute && LibraryNavigation}
        <LibraryNavigation
          variant="tabs"
          items={librarySections}
          active={route.split("/").at(-1) ?? "playlists"}
          label="Library sections"
          class="route-tabs library-tabs"
        />
      {/if}

      {#if Notice && (onboardingError || onboardingState?.recoveryNotices.includes("backend_identity_missing"))}
        <Notice tone="warn" title="Media server connection needs attention." class="mb-4">
          {onboardingError ||
            "The identity saved during setup is no longer available. Sign in again or review the media server connection."}
        </Notice>
      {/if}

      {#if showsBackendAccess && BackendAccessWarning}<BackendAccessWarning />{/if}

      {#if Notice && authError}
        <Notice tone="error" urgent title="Sign out failed." class="mb-4">
          {authError}
          {#snippet action()}<Button
              variant="text"
              size="icon"
              aria-label="Dismiss sign out error"
              onclick={() => (authError = "")}
            >
              <X size={18} aria-hidden="true" />
            </Button>{/snippet}
        </Notice>
      {/if}

      {#if PageHeader && route === "/" && administrator && onboardingState?.libraryIndex?.state === "waiting_for_subsonic_access"}
        <!-- Background reads of a Subsonic library need one listener's stored sign-in; until then nothing is indexed. -->
        <section class="panel m-4 p-5" aria-label="Library index">
          <PageHeader
            title="Your Subsonic library isn't indexed yet"
            description={onboardingState.libraryIndex.message ??
              "Allstarr needs one listener to allow Subsonic access before it can read the library in the background."}
          >
            {#snippet actions()}<Button href={onboardingState?.libraryIndex?.action?.href ?? "#/sources/accounts"}>
                Allow Subsonic access
              </Button>{/snippet}
          </PageHeader>
        </section>
      {/if}
      {#if PageHeader && route === "/" && administrator && onboardingState && !onboardingState.completed}
        <section class="panel m-4 p-5" aria-label="Setup progress">
          {#if setupImportPending}
            <!-- An automatic upgrade imports version 2's settings before anyone signs in; this stays until the result is looked at. -->
            <PageHeader
              title="Your Allstarr 2 settings were brought over"
              description={(importedOn ? `Imported ${importedOn}. ` : "") +
                "Some accounts or playlists may be off until you sign in to them again. See what came over and what still needs you."}
            >
              {#snippet actions()}<Button href="#/settings/setup?step=legacy-environment">
                  See what was imported
                </Button>{/snippet}
            </PageHeader>
          {:else}
            <PageHeader
              title={setupStarted ? "Continue setting up Allstarr" : "Set up Allstarr"}
              description={setupStarted ? "Your progress is saved. Next up:" : "Next up:"}
            >
              {#snippet status()}<ul class="m-0 list-none p-0 text-sm text-ink-muted">
                  {#each (onboardingState?.steps ?? [])
                    .filter(step => step.state === "pending")
                    .slice(0, 3) as step}<li>
                      {step.title} · {step.required ? "Required" : "Optional"}
                    </li>{/each}
                </ul>{/snippet}
              {#snippet actions()}<Button href="#/settings/setup">
                  {setupStarted ? "Continue setup" : "Start setup"}
                </Button>{/snippet}
            </PageHeader>
          {/if}
        </section>
      {/if}
      {#if forbiddenRoute}
        {#if EmptyState}<EmptyState
            title="This workspace is for administrators."
            description="Your Home, listening preferences, playlists, accounts, and personal activity remain available."
          >
            {#snippet action()}<Button href="#/">Go to Home</Button><Button
                variant="outline"
                href="#/settings/listening"
              >
                Listening settings
              </Button>{/snippet}
          </EmptyState>{/if}
      {:else if ActiveView && loadedViewKey === viewKey(route)}
        {#key `${loadedViewKey}:${administrator}`}
          <ActiveView {...activeProps} />
        {/key}
      {:else if viewError && loadedRoute === route}
        <RouteError
          eyebrow="View unavailable"
          title={`${activeDestination.label} could not be loaded.`}
          message={viewError}
          onRetry={() => window.location.reload()}
        />
      {:else if viewLoader(route)}
        {#if RowsSkeleton}<RowsSkeleton label={`Loading ${activeDestination.label}`} />{/if}
      {:else if EmptyState}
        <EmptyState
          title="This Allstarr view does not exist."
          description="Use the navigation to return to a current workspace."
        />
      {/if}
    </main>
  </div>

  <!-- eslint-disable-next-line no-restricted-syntax -- the phone navigation drawer is part of the shell, not a page dialog -->
  <Dialog.Root bind:open={mobileMenuOpen}>
    <Dialog.Portal>
      <Dialog.Overlay class="dialog-overlay" />
      <!-- eslint-disable-next-line no-restricted-syntax -- the phone navigation drawer, as above -->
      <Dialog.Content
        class="source-dialog mobile-menu-sheet"
        onCloseAutoFocus={event => {
          event.preventDefault();
          (mobileMenuTrigger?.offsetParent ? mobileMenuTrigger : sidebarExpander)?.focus();
        }}
      >
        <header>
          <div>
            <Dialog.Title>More</Dialog.Title>
            <Dialog.Description>
              {administrator
                ? "Preferences, sources, settings and your account."
                : "Preferences, connections and your account."}
            </Dialog.Description>
          </div>
          <Dialog.Close class="icon-button" aria-label="Close more destinations">
            <X size={18} aria-hidden="true" />
          </Dialog.Close>
        </header>

        <div class="mobile-menu-body">
          <section class="mobile-sheet-profile" aria-label="Signed-in account">
            <span class="avatar" aria-hidden="true">
              {#if session.user?.avatarUrl && !avatarFailed}
                <img src={adminUrl(session.user.avatarUrl)} alt="" onerror={() => (avatarFailed = true)} />
              {:else}
                <span>{initials}</span>
              {/if}
            </span>
            <span>
              <strong>{session.user?.name}</strong>
              <small>{session.backend}</small>
            </span>
          </section>

          <nav class="mobile-menu-destinations" aria-label="More destinations">
            {#each moreDestinations as destination}
              <a
                href={destination.href}
                class:active={activeDestination.href === destination.href}
                aria-current={activeDestination.href === destination.href ? "page" : undefined}
                onclick={() => (mobileMenuOpen = false)}
              >
                <span class="nav-icon"><UiIcon name={destination.icon} /></span>
                <span>
                  <strong>{destination.label}</strong>
                  <small>
                    {destination.href === "#/settings/listening"
                      ? "Quality, explicit songs and track labels for your account"
                      : destination.href === "#/report"
                        ? "Send a note to your administrator"
                        : destination.label === "Sources"
                          ? administrator
                            ? "Music services, accounts and extensions"
                            : "Music services and your accounts"
                          : "Deployment and operator controls"}
                  </small>
                </span>
              </a>
            {/each}
          </nav>

          <div class="mobile-menu-actions">
            <button type="button" onclick={cycleTheme}>
              <ThemeIcon aria-hidden="true" />
              <span>
                <strong>Appearance</strong>
                <small>{themeMode[0].toUpperCase() + themeMode.slice(1)} · switch to {nextTheme}</small>
              </span>
            </button>
            <button type="button" disabled={authBusy} onclick={() => void logout()}>
              <UiIcon name="logout" />
              <span>
                <strong>{authBusy ? "Signing out…" : "Sign out"}</strong> <small>End this Allstarr session</small>
              </span>
            </button>
          </div>
        </div>
      </Dialog.Content>
    </Dialog.Portal>
  </Dialog.Root>
{/if}

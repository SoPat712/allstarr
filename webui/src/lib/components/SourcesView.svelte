<script lang="ts">
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import { countLabel } from "$lib/count-label";
  import PageStatus from "$lib/components/patterns/PageStatus.svelte";
  import FilterSegments from "$lib/components/patterns/FilterSegments.svelte";
  import ItemRow from "$lib/components/patterns/ItemRow.svelte";
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import EmptyState from "$lib/components/patterns/EmptyState.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import SearchField from "$lib/components/SearchField.svelte";
  import { Switch } from "$lib/components/ui/switch";
  import { diagnosticFailureMessage, diagnosticIsNeutral, type DiagnosticFailure } from "$lib/diagnostics";
  import { toast } from "$lib/toasts";
  import { onMount, tick } from "svelte";
  import { goto } from "$app/navigation";
  import { DropdownMenu } from "$lib/components/ui/dropdown-menu";
  import { ChevronRight, LockKeyhole, MoreHorizontal, PackagePlus, Plus, Radio } from "@lucide/svelte";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";
  import { Checkbox } from "$lib/components/ui/checkbox";
  import { Badge } from "$lib/components/ui/badge";
  import { Button } from "$lib/components/ui/button";
  import RefreshButton from "$lib/components/RefreshButton.svelte";
  import {
    home,
    appleDownload,
    ApiError,
    normalizeResponse,
    type AppleDownloadStatus,
    settings,
    sources,
    type ConnectivityResult,
    type ConfigField,
    type CtsMeasurement,
    type ProviderAccount,
    type ProviderDefinition,
    type ProviderHealth,
    type ProviderSetting,
    type ProviderScore,
    type ProviderSummary,
    type UiSchema,
    type ScrobbleDelivery,
    extensions,
    type ExtensionPackage,
  } from "$lib/api";
  import ConnectivityBars from "$lib/components/ConnectivityBars.svelte";
  import SourceUseSettings from "$lib/components/SourceUseSettings.svelte";
  import ProviderArtwork from "$lib/components/ProviderArtwork.svelte";
  import PlaylistConsent from "$lib/components/PlaylistConsent.svelte";
  import SelectField from "$lib/components/SelectField.svelte";
  import { fieldValue } from "$lib/settings";
  import { relativeTime } from "$lib/activity";
  import { sessionSummary } from "$lib/extensions";
  import { deliveryCounts, deliveryBreakdown } from "$lib/source-deliveries";
  import {
    accountSettings,
    accountAudience,
    accountDisplayLabel,
    retryLine,
    accountOwnershipLabel,
    leftoverReasons,
    providerDisplayName,
    sourceWordTone,
    summaryWords,
    workSentence,
    workSplit,
    ctsMeasurementLabel,
    humanize,
    checkName,
    checkGuide,
    checkStatusLabel,
    sourceProblemLabel,
    sourceStatusLabel,
    checkStatusState,
    groupSourceChecks,
    type SourceCheck,
    sourceHasChecks,
    sourceNeedsAccount,
    sourceOriginLabel,
    sourceStatus,
    sourceCounts,
    sourceUpdateNeedsRefresh,
    sourceTimingLabel,
    sourceStartTimeLabel,
    settingDefault,
    sourceServerFields,
    sourceDescription,
    serviceWorkSentence,
    isPausedCheck,
    sourceMetrics,
  } from "$lib/sources";
  import { createRefreshScheduler, liveUpdates } from "$lib/live-updates.svelte";

  let {
    mode = "services",
    administrator,
    backend = "",
    currentUserId = "",
    initialSource = "",
    initialSection = "data",
    initialConnect = false,
    serviceId = "",
    from = "",
    focusAccount = "",
  }: {
    mode?: "services" | "accounts";
    administrator: boolean;
    backend?: string;
    currentUserId?: string;
    initialSource?: string;
    initialSection?: string;
    initialConnect?: boolean;
    serviceId?: string;
    from?: string;
    focusAccount?: string;
  } = $props();

  let schema = $state<UiSchema | null>(null);
  let accounts = $state<ProviderAccount[]>([]);
  let audienceUsers = $state<{ id: string; displayName: string }[]>([]);
  let health = $state<ProviderHealth[]>([]);
  let summaries = $state<ProviderSummary[]>([]);
  let measurements = $state<CtsMeasurement[]>([]);
  let config = $state<Record<string, unknown>>({});
  let listenersCanConnectOwnAccounts = $state(true);
  let loading = $state(true);
  let refreshing = $state(false);
  let error = $state("");
  let action = $state("");
  let connectOpen = $state(false);
  let connectProviderId = $state("");
  let appleDownloadOpen = $state(false);
  let tryOpen = $state(false);
  let tryTarget = $state<{ provider: ProviderDefinition; account: ProviderAccount | null; capability: string } | null>(
    null,
  );
  const checkToasts = new Map<string, number>();
  const lyricSearchSources = $derived.by(() => {
    const ordered = schema?.priorityGroups?.find(group => group.id === "metadata")?.providers ?? [];
    const candidates =
      schema?.providers.filter(
        item =>
          item.useMode !== "off" &&
          item.status !== "disabled" &&
          (item.categories?.includes("metadata") ||
            item.runtimeCapabilities?.some(capability => capability.id === "metadata" && capability.canAttempt)),
      ) ?? [];
    return candidates
      .toSorted((a, b) => {
        const rank = (id: string) => (ordered.includes(id) ? ordered.indexOf(id) : ordered.length);
        return rank(a.id) - rank(b.id);
      })
      .map(provider => ({
        provider,
        account:
          accounts.find(
            item => item.providerId === provider.id && item.enabled && item.ownerUserId === currentUserId,
          ) ??
          accounts.find(item => item.providerId === provider.id && item.enabled && item.scope === "Shared") ??
          null,
      }));
  });
  const playsMusic = (item: ProviderDefinition) =>
    item.categories?.some(category => ["streaming", "download"].includes(category.toLowerCase())) ?? false;
  const tryable = new Set(["metadata", "lyrics", "playlist", "streaming", "download", "scrobbling"]);

  function openTry(
    providerDefinition: ProviderDefinition | undefined,
    account: ProviderAccount | null,
    capability: string,
  ) {
    if (!providerDefinition) return;
    const key = `${account?.id ?? providerDefinition.id}:${capability}`;
    const notification = checkToasts.get(key);
    if (notification !== undefined) toast.dismiss(notification);
    checkToasts.delete(key);
    tryTarget = { provider: providerDefinition, account, capability };
    tryOpen = true;
  }

  // A session extension signs in inside its account card; take the reader there and focus the step to take.
  function goToSignIn(account?: ProviderAccount) {
    const panel = document.querySelector<HTMLElement>(
      account ? `#connection-${CSS.escape(account.id)} .extension-session` : ".extension-session",
    );
    if (!panel) return;
    const reduced = window.matchMedia("(prefers-reduced-motion: reduce)").matches;
    panel.scrollIntoView({ behavior: reduced ? "auto" : "smooth", block: "start" });
    const action = [...panel.querySelectorAll<HTMLButtonElement>("button:not([disabled])")].find(button =>
      /Sign in|Start verification|Get a new link/.test(button.textContent ?? ""),
    );
    action?.focus({ preventScroll: true });
  }
  // One banner per account says what needs a sign-in, instead of the same sentence on every check.
  function accountSignIn(account: ProviderAccount, capabilities: ProviderHealth[]) {
    if (account.leftover || !account.enabled) return null;
    // A session extension's sign-in is its session: an older check that said "sign in" doesn't count once it's signed in,
    // and the card's own sign-in line says what to do.
    if (provider(account.providerId)?.usesSignedSession && account.session?.state === "signed-in") return null;
    if (sessionPackage(account)) return null;
    const needing = capabilities
      .filter(item => !item.stale && !item.ready && checkGuide(item.reasonCode)?.signIn)
      .map(item => checkName(item.capability));
    const state = accountState(account);
    if (!needing.length && state !== "Sign in needed") return null;
    const name = providerDisplayName(providers, account.providerId);
    const missing = !provider(account.providerId)?.usesSignedSession && !account.secret.configured;
    return {
      title: missing ? `${name} isn't signed in` : `Sign in to ${name} again`,
      detail: needing.length
        ? `${new Intl.ListFormat("en", { type: "conjunction" }).format(needing)} ${needing.length === 1 ? "needs" : "need"} it.`
        : "Its checks can't run until then.",
    };
  }
  function signIn(account: ProviderAccount) {
    if (provider(account.providerId)?.usesSignedSession) goToSignIn(account);
    else configure(account);
  }
  // Extension packages, read only when an administrator opens a service whose extension keeps a sign-in.
  let packages = $state<ExtensionPackage[]>([]);
  let packagesRead = "";
  $effect(() => {
    const source = pageSource;
    if (!administrator || !source?.usesSignedSession || packagesRead === source.id) return;
    packagesRead = source.id;
    void extensions
      .packages()
      .then(items => {
        packages = items;
      })
      .catch(() => {});
  });
  // The sign-in of an extension connection in a sentence, for readers who don't manage it.
  function sessionLine(account: ProviderAccount) {
    const state = account.session?.state ?? "signed-out";
    const summary = sessionSummary({
      state:
        state === "signed-in"
          ? "signed_in"
          : state === "needs-verification"
            ? "verification_pending"
            : state === "expired"
              ? "expired"
              : "signed_out",
      expiresAt: account.session?.expiresAt,
      renewsAutomatically: account.session?.renewsAutomatically,
    });
    return `${summary.label}. ${summary.detail}`;
  }
  // The extension package whose sign-in an account card shows, when an administrator can act on it.
  function sessionPackage(account: ProviderAccount) {
    if (!administrator || account.leftover || !provider(account.providerId)?.usesSignedSession) return undefined;
    return packages.find(item => item.active && item.usesSignedSession && item.extensionId === account.providerId);
  }
  let appleStatus = $state<AppleDownloadStatus | null>(null);
  let appleStatusError = $state("");
  let appleRequest = 0;
  const appleAccount = $derived(
    accounts.find(
      account => account.providerId === "apple-musickit" && account.enabled && account.ownerUserId === currentUserId,
    ) ?? accounts.find(account => account.providerId === "apple-musickit" && account.enabled),
  );
  const appleLoginState = $derived(
    String(appleStatus?.login_state || appleStatus?.account?.state || "")
      .toLowerCase()
      .replaceAll("-", "_"),
  );
  const appleSessionLabel = $derived(
    !administrator
      ? "An administrator manages sign-in"
      : !appleStatus
        ? appleStatusError
          ? "Couldn't check"
          : "Checking setup…"
        : !appleStatus.staged || !appleStatus.daemon_running || !appleStatus.wrapper_healthy
          ? "Not set up"
          : appleLoginState.includes("mismatch")
            ? "Use the same Apple account"
            : ["awaiting_2fa", "awaiting2fa", "needs_2fa", "2fa_required", "two_factor_required"].includes(
                  appleLoginState,
                )
              ? "Waiting for 2FA code"
              : appleStatus.logged_in
                ? "Signed in"
                : "Signed out",
  );

  async function loadAppleStatus() {
    const current = ++appleRequest;
    try {
      const result = await appleDownload.status();
      if (current === appleRequest) {
        appleStatus = result;
        appleStatusError = "";
      }
    } catch {
      if (current === appleRequest)
        appleStatusError = "Apple Music setup could not be checked. Open step 2 and refresh status.";
    }
  }
  $effect(() => {
    if (administrator && pageId === "apple-musickit") void loadAppleStatus();
  });
  // Why an account brought over from Allstarr 2 was left off: the last import's check result, by service. Read once,
  // only when an administrator has an account that is off.
  let importReasons = $state<Record<string, string>>({});
  let importReasonsRead = false;
  $effect(() => {
    if (!administrator || importReasonsRead || !accounts.some(account => !account.enabled)) return;
    importReasonsRead = true;
    void settings
      .migrationStatus()
      .then(status => {
        // The latest check of each account across every import, so a later import doesn't hide an earlier one's reasons.
        const checks = status.accountChecks ?? status.lastResult?.accountChecks ?? [];
        // The reasons were written for the import report; here, on Accounts itself, "in Sources → Accounts" points nowhere.
        importReasons = Object.fromEntries(
          checks
            .filter(check => !check.enabled && check.reason)
            .map(check => [
              check.providerId.toLowerCase(),
              check.reason.replace(/\s+(?:in|under) Sources\s*[›→>]\s*Accounts/gi, "").replace(/\s+\./g, "."),
            ]),
        );
      })
      .catch(() => {});
  });
  function diagnosticError(cause: unknown, capability?: string) {
    const details = cause instanceof ApiError ? (normalizeResponse(cause.details) as DiagnosticFailure) : {};
    return diagnosticFailureMessage({ ...details, capability });
  }
  let configureOpen = $state(false);
  let checkingAll = $state(false);
  let accessOpen = $state(false);
  let selectedAccount = $state<ProviderAccount | null>(null);
  let listFilter = $state("attention");
  let moreOpen = $state(false);
  let moreSourceId = "";
  let sourceUndo = $state<{ providerId: string; run: () => Promise<void> } | null>(null);
  let undoing = $state(false);
  let search = $state("");
  let kind = $state("all");
  let filterInitialized = false;
  let deliveries = $state<ScrobbleDelivery[]>([]);
  let deliveryCountComplete = $state(false);
  const deliverySummary = $derived(deliveryCountComplete ? deliveryCounts(deliveries) : { waiting: 0, unsendable: 0 });
  let deliverySection = $state<HTMLDivElement | null>(null);
  $effect(() => {
    if (initialSection === "scrobble-problems" && deliverySection) {
      const section = deliverySection;
      void tick().then(() => {
        section.focus({ preventScroll: true });
        section.scrollIntoView({ block: "start" });
      });
    }
  });
  let deliveryRefresh = $state(0);
  const accountsPage = $derived(mode === "accounts" || from === "accounts" || initialSection === "playlist-editing");
  const panelAccount = $derived(focusAccount ? accounts.find(account => account.id === focusAccount) : undefined);
  let addSourceOpen = $state(false);
  let removal = $state<ProviderAccount | null>(null);
  let removeOpen = $state(false);
  let testResults = $state<Record<string, ConnectivityResult>>({});
  let consumedSourceLink = "";
  let ConnectSourceDialog = $state<typeof import("$lib/components/ConnectSourceDialog.svelte").default | null>(null);
  let AccountAccessDialog = $state<typeof import("$lib/components/AccountAccessDialog.svelte").default | null>(null);
  let AppleDownloadDialog = $state<typeof import("$lib/components/AppleDownloadDialog.svelte").default | null>(null);
  let ProviderTryDialog = $state<typeof import("$lib/components/ProviderTryDialog.svelte").default | null>(null);

  $effect(() => {
    if ((connectOpen || configureOpen) && !ConnectSourceDialog)
      void import("$lib/components/ConnectSourceDialog.svelte")
        .then(module => {
          ConnectSourceDialog = module.default;
        })
        .catch(() => {
          connectOpen = false;
          configureOpen = false;
          toast.error("The connection form could not be loaded. Try again.");
        });
  });
  $effect(() => {
    if (accessOpen && !AccountAccessDialog)
      void import("$lib/components/AccountAccessDialog.svelte")
        .then(module => {
          AccountAccessDialog = module.default;
        })
        .catch(() => {
          accessOpen = false;
          toast.error("The access editor could not be loaded. Try again.");
        });
  });
  $effect(() => {
    if (appleDownloadOpen && !AppleDownloadDialog)
      void import("$lib/components/AppleDownloadDialog.svelte")
        .then(module => {
          AppleDownloadDialog = module.default;
        })
        .catch(() => {
          appleDownloadOpen = false;
          toast.error("Apple Music sign-in could not be loaded. Try again.");
        });
  });
  $effect(() => {
    if (tryOpen && !ProviderTryDialog)
      void import("$lib/components/ProviderTryDialog.svelte")
        .then(module => {
          ProviderTryDialog = module.default;
        })
        .catch(() => {
          tryOpen = false;
          toast.error("Source tests could not be loaded. Try again.");
        });
  });

  const providers = $derived(
    [...(schema?.providers ?? [])].toSorted((left, right) => {
      const section = (item: ProviderDefinition) =>
        sourceStatus(item, accounts, health) === "disabled"
          ? 2
          : !sourceNeedsAccount(item) || providerAccounts(item.id).some(account => account.enabled)
            ? 0
            : 1;
      const order = {
        degraded: 0,
        needs_verification: 1,
        needs_config: 1,
        partial_config: 1,
        available: 2,
        configured: 3,
        healthy: 4,
        disabled: 5,
      };
      return (
        section(left) - section(right) ||
        (order[sourceStatus(left, accounts, health) as keyof typeof order] ?? 2) -
          (order[sourceStatus(right, accounts, health) as keyof typeof order] ?? 2) ||
        left.name.localeCompare(right.name)
      );
    }),
  );
  let scores = $state<ProviderScore[]>([]);
  const scoreOf = (id: string) =>
    scores.find(item => item.providerId.toLowerCase() === id.toLowerCase())?.score ?? null;
  const qualityOf = (id: string) =>
    scores.find(item => item.providerId.toLowerCase() === id.toLowerCase())?.quality?.typical;
  let scoresRequested = false;
  $effect(() => {
    if (!administrator || scoresRequested) return;
    scoresRequested = true;
    void sources
      .scores()
      .then(result => {
        scores = result.providers ?? [];
      })
      .catch(() => {});
  });

  const canConnectAccounts = $derived(administrator || listenersCanConnectOwnAccounts);
  // Home repeats these counts, so both read them from one place.
  const counts = $derived(sourceCounts(providers, accounts, health));
  const mySources = $derived(counts.inUse);
  const needsSetup = $derived(counts.attention);
  const pageId = $derived(
    serviceId || (initialSource && !(initialConnect && mode === "accounts") ? initialSource : ""),
  );
  const pageSource = $derived(pageId ? (provider(pageId) ?? null) : null);
  const backHref = $derived(accountsPage ? "#/sources/accounts" : "#/sources/services");

  function servicePath(id: string, account?: string) {
    const query = new URLSearchParams();
    if (accountsPage) query.set("from", "accounts");
    if (account) query.set("account", account);
    const search = query.toString();
    return `#/sources/services/${encodeURIComponent(id)}${search ? `?${search}` : ""}`;
  }
  const offSources = $derived(
    providers.filter(item => item.useMode === "off" || sourceStatus(item, accounts, health) === "disabled"),
  );
  const filteredSources = $derived(
    (listFilter === "attention"
      ? needsSetup
      : listFilter === "in-use"
        ? mySources
        : listFilter === "off"
          ? offSources
          : providers
    ).filter(
      item =>
        item.name.toLowerCase().includes(search.trim().toLowerCase()) &&
        (kind === "all" || item.categories?.includes(kind)),
    ),
  );
  // Accounts are sign-ins someone added. Connections an extension makes for itself belong to its service, not here.
  const listedAccounts = $derived(accounts.filter(account => !account.automatic));
  const signInsFor = (id: string) => providerAccounts(id).filter(account => !account.automatic && !account.leftover);
  const filteredAccounts = $derived(
    listedAccounts
      .filter(account =>
        `${providerDisplayName(providers, account.providerId)} ${account.displayName} ${account.ownerDisplayName ?? ""}`
          .toLowerCase()
          .includes(search.trim().toLowerCase()),
      )
      .toSorted(
        (left, right) =>
          Number(Boolean(left.leftover)) - Number(Boolean(right.leftover)) ||
          providerDisplayName(providers, left.providerId).localeCompare(
            providerDisplayName(providers, right.providerId),
          ) ||
          Number(provider(left.providerId)?.implementationOrigin === "extension") -
            Number(provider(right.providerId)?.implementationOrigin === "extension"),
      ),
  );
  const kinds = $derived([...new Set(providers.flatMap(item => item.categories ?? []))].sort());

  $effect(() => {
    if (!pageSource || moreSourceId === pageSource.id) return;
    moreSourceId = pageSource.id;
    moreOpen =
      initialSection === "configuration" ||
      Boolean(pageSource.usesSignedSession) ||
      pageSource.id === "apple-musickit" ||
      pageSource.connectionKind === "operator_managed";
  });

  function closePanel() {
    void goto(backHref, { keepFocus: true, noScroll: true });
  }
  async function undoSourceSetting() {
    if (!sourceUndo || undoing) return;
    const change = sourceUndo;
    undoing = true;
    try {
      await change.run();
      if (sourceUndo === change) sourceUndo = null;
      toast.saved(`sources:${change.providerId}`, "Source setting restored.");
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "The source setting could not be restored.");
    } finally {
      undoing = false;
    }
  }
  // What a service row and the panel's summary say about a service, after its one word.
  function sourceState(item: ProviderDefinition) {
    const problem = sourceProblemLabel(item, accounts, health);
    const state = sourceStatus(item, accounts, health);
    const timing = sourceTimingLabel(item, summary(item.id));
    return item.useMode === "off" || state === "disabled"
      ? "Not used"
      : problem || state === "degraded"
        ? sourceWorkLine(item) || problem || "Some checks aren't passing"
        : state === "needs_verification"
          ? "Sign in again to use it"
          : state === "needs_config"
            ? accountOff(item)
              ? "Sign in again to switch the account on"
              : "Connect an account to use this source"
            : [qualityOf(item.id), ["Not applicable", "Not measured yet"].includes(timing) ? "" : timing]
                .filter(Boolean)
                .join(" · ") ||
              (sourceNeedsAccount(item)
                ? "Account connected"
                : automaticOnly(item)
                  ? "Connects by itself"
                  : "No account needed");
  }
  function sourceFact(item: ProviderDefinition) {
    return `${sourceOriginLabel(item)} · ${sourceState(item)}`;
  }
  // The panel's summary: the service's state and when it was last checked. The header already names its origin.
  function panelSentence(item: ProviderDefinition) {
    const state = sourceStatus(item, accounts, health);
    const line = ["healthy", "degraded"].includes(state)
      ? sourceWorkLine(item) || sourceState(item)
      : sourceState(item);
    const checkedAt = sourceMetrics(item, inUseChecks(item)).checkedAt;
    return checkedAt && item.useMode !== "off" && state !== "disabled"
      ? `${line} Checked ${relativeTime(checkedAt)}.`.replace(/([^.])\s+Checked/, "$1. Checked")
      : line;
  }
  // A service whose only connections are ones its extension made by itself: nobody signs in to it.
  const automaticOnly = (item: ProviderDefinition) => {
    const own = providerAccounts(item.id).filter(account => !account.leftover);
    return own.length > 0 && own.every(account => account.automatic);
  };
  // The checks of a service that count: its own and those of accounts in use, never a leftover's.
  const inUseChecks = (item: ProviderDefinition) =>
    providerHealth(item.id).filter(check => !check.accountLeftover && !check.stale);
  // When the service lets Allstarr use what it paused again: the soonest retry it gave.
  function sourceRetryAt(item: ProviderDefinition) {
    return (
      inUseChecks(item)
        .filter(check => isPausedCheck(check))
        .map(check => check.retryAt ?? check.automaticRetryAt)
        .filter((value): value is string => Boolean(value))
        .toSorted()[0] ??
      providerAccounts(item.id)
        .map(account => account.retryAt)
        .filter((value): value is string => Boolean(value))
        .toSorted()[0]
    );
  }
  function sourceWorkLine(item: ProviderDefinition) {
    return serviceWorkSentence(
      inUseChecks(item),
      id => {
        const account = accounts.find(entry => entry.id === id);
        if (!account) return "one account";
        const label = accountDisplayLabel(account, item.name);
        if (label) return label;
        if (account.scope === "Shared") return "the shared account";
        if (account.ownerUserId === currentUserId) return "your account";
        return account.ownerDisplayName ? `${account.ownerDisplayName}'s account` : "a personal account";
      },
      sourceRetryAt(item),
    );
  }
  // An account that is connected but switched off (an imported one whose sign-in failed) is not missing setup.
  const accountOff = (item: ProviderDefinition) =>
    accounts.some(account => account.providerId.toLowerCase() === item.id.toLowerCase() && !account.enabled);
  function sourceLabel(item: ProviderDefinition) {
    const state = sourceStatus(item, accounts, health);
    if (item.useMode === "off" || state === "disabled") return "Off";
    if (state === "needs_config" && accountOff(item)) return "Off";
    if (item.useMode === "manualOnly") return "Manual only";
    if (state === "needs_verification") return "Sign in needed";
    if (state === "degraded") return sourceWork(item).working.length ? "Partly working" : "Not working";
    if (state === "healthy") return "Working";
    // Connected but not checked since the server started: nothing yet says it works.
    if (state === "configured") return "Not checked yet";
    return sourceStatusLabel(state);
  }
  function sourceTone(item: ProviderDefinition): "ok" | "stop" | "warn" | "neutral" {
    const label = sourceLabel(item);
    return ["Off", "Manual only", "Available", "Not checked yet"].includes(label) ? "neutral" : sourceWordTone(label);
  }
  // What works and what doesn't for a service, from its accounts in use (leftovers don't count) and its own checks.
  function sourceWork(item: ProviderDefinition) {
    return workSplit(providerHealth(item.id).filter(check => !check.accountLeftover));
  }
  const deliveriesFor = (account: ProviderAccount) =>
    deliveries.filter(
      item =>
        item.destinationAccountId === account.id ||
        (!item.destinationAccountId && item.suggestedDestinationAccountId === account.id),
    );
  function waitingFor(account: ProviderAccount) {
    return deliveriesFor(account).length;
  }
  // Why a row's listens are waiting, so "35 waiting" says what kind of problem it is.
  const waitingDetail = (group: ProviderAccount[]) => deliveryBreakdown(group.flatMap(deliveriesFor));
  // One word per account, the same everywhere on the page: Working, Partly working, Sign in needed, Not working, Off or
  // Not checked yet. Listens waiting to be sent say so instead.
  function accountState(account: ProviderAccount): string {
    if (account.leftover) return "Not used";
    if (!account.enabled) return "Off";
    const waiting = waitingFor(account);
    if (waiting) return `${waiting} waiting`;
    if (account.summary) return summaryWords[account.summary];
    if (!provider(account.providerId)?.usesSignedSession && (!account.secret.configured || account.secret.revoked))
      return "Sign in needed";
    const checks = providerHealth(account.providerId).filter(
      item => (!item.providerAccountId || item.providerAccountId === account.id) && !item.stale,
    );
    if (checks.some(item => item.providerAccountId === account.id && item.signInExpired)) return "Sign in needed";
    const { working, failing, paused } = workSplit(checks);
    if (failing.length || paused.length) return working.length ? "Partly working" : "Not working";
    return working.length ? "Working" : "Not checked yet";
  }
  // What an account can and can't do, in one sentence.
  function accountWork(account: ProviderAccount, capabilities: ProviderHealth[]) {
    // The server's failing list doesn't say why; a retry time means the service paused them.
    const split =
      account.working || account.failing
        ? account.retryAt
          ? { working: account.working ?? [], failing: [], paused: account.failing ?? [] }
          : { working: account.working ?? [], failing: account.failing ?? [], paused: [] }
        : workSplit(capabilities);
    return workSentence(split.working, split.failing, split.paused, account.retryAt);
  }
  const panelIndex = $derived(
    panelAccount
      ? filteredAccounts.findIndex(account => account.id === panelAccount.id)
      : filteredSources.findIndex(item => item.id === pageId),
  );
  const panelCount = $derived(panelAccount ? filteredAccounts.length : filteredSources.length);

  function panelNavigate(offset: number) {
    if (panelAccount) {
      const index = filteredAccounts.findIndex(account => account.id === panelAccount.id);
      const next = filteredAccounts[index + offset];
      if (next) void goto(servicePath(next.providerId, next.id), { keepFocus: true, noScroll: true });
    } else {
      const index = filteredSources.findIndex(item => item.id === pageId);
      const next = filteredSources[index + offset];
      if (next) void goto(servicePath(next.id), { keepFocus: true, noScroll: true });
    }
  }
  function canCheckSource(item: ProviderDefinition) {
    return (
      providerAccounts(item.id).some(account => account.enabled && account.canManage) ||
      item.runtimeCapabilities?.some(check => check.canTest) ||
      providerHealth(item.id).some(check => check.canTest)
    );
  }
  // Check again checks every account of the service in use, one after another, or the service itself without one.
  async function checkSource(item: ProviderDefinition) {
    const own = providerAccounts(item.id).filter(account => account.enabled && account.canManage && !account.leftover);
    if (own.length) {
      checkingAll = true;
      try {
        for (const account of own) await test(account);
      } finally {
        checkingAll = false;
      }
    } else {
      const check = item.runtimeCapabilities?.find(check => check.canTest);
      const capability = check?.id ?? providerHealth(item.id).find(check => check.canTest)?.capability;
      if (capability) await testWithoutAccount(item, capability);
    }
  }
  const canManageAllAccounts = $derived(administrator);
  // An account has something to sign in with only when its service asks for settings; extension connections that sign
  // in through their own sign-in, and automatic ones, have none.
  const editsSignIn = (account: ProviderAccount) =>
    !account.automatic &&
    accountSettings(provider(account.providerId) ?? { id: account.providerId, name: account.displayName }).length > 0;

  function provider(id: string) {
    return providers.find(item => item.id.toLowerCase() === id.toLowerCase());
  }

  function providerAccounts(id: string) {
    return accounts.filter(account => account.providerId.toLowerCase() === id.toLowerCase());
  }

  function providerHealth(id: string) {
    return health.filter(item => item.provider.toLowerCase() === id.toLowerCase());
  }

  function summary(id: string) {
    return summaries.find(item => item.providerId.toLowerCase() === id.toLowerCase());
  }

  let followUps: ReturnType<typeof setTimeout>[] = [];
  // Signing in or changing an account starts checks in the background; pick up their results as they finish.
  async function refreshAndFollow() {
    await refresh();
    for (const timer of followUps) clearTimeout(timer);
    followUps = [5_000, 15_000, 45_000].map(delay => setTimeout(() => void refresh(), delay));
  }

  $effect(() => () => {
    for (const timer of followUps) clearTimeout(timer);
  });

  let refreshTask: Promise<void> | null = null;

  function refresh(): Promise<void> {
    if (!refreshTask)
      refreshTask = loadSources().finally(() => {
        refreshTask = null;
      });
    return refreshTask;
  }

  async function loadSources() {
    error = "";
    const requests: Promise<unknown>[] = [home.schema(), sources.accounts()];
    if (administrator) requests.push(home.providers(), sources.health(), sources.cts(), settings.config());
    // A session extension's package revision changes when it updates; its sign-in actions must send the current one.
    const packagesRequest = administrator && pageSource?.usesSignedSession ? extensions.packages() : null;
    const results = await Promise.allSettled(requests);
    if (packagesRequest) packages = await packagesRequest.catch(() => packages);
    if (results[0].status === "fulfilled") schema = results[0].value as UiSchema;
    if (results[1].status === "fulfilled") {
      const response = results[1].value as {
        listenersCanConnectOwnAccounts?: boolean;
        audienceUsers?: { id: string; displayName: string }[];
        accounts: ProviderAccount[];
      };
      accounts = response.accounts;
      audienceUsers = response.audienceUsers ?? [];
      listenersCanConnectOwnAccounts = response.listenersCanConnectOwnAccounts ?? true;
    } else if (!administrator) {
      listenersCanConnectOwnAccounts = schema?.listenersCanConnectOwnAccounts ?? true;
    }
    if (administrator) {
      if (results[2]?.status === "fulfilled")
        summaries = (results[2].value as { providers: ProviderSummary[] }).providers;
      if (results[3]?.status === "fulfilled") health = results[3].value as ProviderHealth[];
      if (results[4]?.status === "fulfilled")
        measurements = (results[4].value as { measurements: CtsMeasurement[] }).measurements;
      if (results[5]?.status === "fulfilled") config = results[5].value as Record<string, unknown>;
    }
    const failed = results.filter(result => result.status === "rejected");
    if (failed.length)
      error = failed[0].reason instanceof Error ? failed[0].reason.message : "Source state is unavailable.";
    if (!filterInitialized && schema) {
      listFilter = needsSetup.length ? "attention" : "in-use";
      filterInitialized = true;
    }
    if (accountsPage) deliveryRefresh++;
    loading = false;
  }

  const refreshScheduler = createRefreshScheduler(refresh);
  const scheduleRefresh = refreshScheduler.schedule;

  async function completed(message: string) {
    connectOpen = false;
    configureOpen = false;
    accessOpen = false;
    toast.success(message);
    await refresh();
  }

  function configure(account: ProviderAccount) {
    selectedAccount = account;
    configureOpen = true;
  }

  $effect(() => {
    if (!initialSource || !initialConnect || mode !== "accounts") {
      consumedSourceLink = "";
      return;
    }
    const link = `${initialSource}\0${initialConnect}`;
    if (!schema || consumedSourceLink === link || !canConnectAccounts) return;
    const item = schema.providers.find(provider => provider.id.toLowerCase() === initialSource.toLowerCase());
    if (!item) return;
    consumedSourceLink = link;
    connectProviderId = item.id;
    connectOpen = true;
  });

  function sourcePurpose(item: ProviderDefinition) {
    if (item.id === "apple-musickit")
      return "Browse the public catalog and connect your personal library with a Media User Token and storefront. Playback, downloads and synced lyrics use the same account after step 2.";
    if (item.id === "spotiflac-apple-music")
      return "Apple Music song details, playlists and lyrics through an extension, including configured translation or pronunciation.";
    if (item.description) return sourceDescription(item.description);
    const uses: Record<string, string> = {
      metadata: "song details",
      streaming: "playback",
      download: "downloads",
      playlists: "playlists",
      lyrics: "lyrics",
      scrobbling: "scrobbling",
      intelligence: "recommendations",
    };
    const purposes = (item.categories ?? []).map(category => uses[category.toLowerCase()]).filter(Boolean);
    if (!purposes.length) return "Open to see what this service provides.";
    const list = purposes.length === 1 ? purposes[0] : `${purposes.slice(0, -1).join(", ")} and ${purposes.at(-1)}`;
    return `Used for ${list}.`;
  }

  function accountSettingValue(account: ProviderAccount, field: ProviderSetting) {
    if (field.sensitive) return account.configuredFields?.includes(field.key) ? "Stored" : "Not set";
    const saved = account.configuration?.[field.key];
    const value = saved ?? settingDefault(field);
    if (value === "" || value == null) return "Not set";
    if (field.type === "toggle") return value === true || value === "true" ? "Enabled" : "Disabled";
    return String(value);
  }

  async function saveServerValue(field: ConfigField, value: string, undo = false) {
    if (action || field.readOnly || field.ownership === "deployment") return;
    const previous = String(fieldValue(config, field));
    action = `setting:${field.key}`;
    try {
      await settings.save({ [field.key]: value });
      await refresh();
      if (!undo)
        toast.success(
          `${field.label} saved.`,
          field.sensitive ? undefined : { label: "Undo", run: () => saveServerValue(field, previous, true) },
        );
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "The setting could not be saved.");
    } finally {
      action = "";
    }
  }

  function resetServerField(event: MouseEvent, field: ConfigField) {
    const input = (event.currentTarget as HTMLButtonElement).form?.elements.namedItem(field.key);
    if (input instanceof HTMLInputElement) {
      input.value = String(settingDefault(field));
      void saveServerValue(field, input.value);
    }
  }

  function manageAccess(account: ProviderAccount) {
    selectedAccount = account;
    accessOpen = true;
  }

  async function toggle(account: ProviderAccount) {
    if (action) return;
    action = account.id;
    try {
      await sources.setEnabled(account, !account.enabled);
      await refresh();
      const saved = accounts.find(item => item.id === account.id);
      toast.success(
        `${account.sourceDisplayName || account.displayName} ${account.enabled ? "paused" : "enabled"}.`,
        saved
          ? {
              label: "Undo",
              run: async () => {
                try {
                  await sources.setEnabled(saved, account.enabled);
                  await refresh();
                } catch (cause) {
                  toast.error(cause instanceof Error ? cause.message : "The account could not be updated.");
                }
              },
            }
          : undefined,
      );
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "The connection could not be updated.");
    } finally {
      action = "";
    }
  }

  function checkNotification(key: string, message: string, kind: "success" | "error" | "info") {
    const previous = checkToasts.get(key);
    if (previous !== undefined) toast.dismiss(previous);
    if (!tryOpen) checkToasts.set(key, toast.show(message, kind));
  }

  async function test(account: ProviderAccount, capability?: string) {
    const key = `${account.id}:${capability ?? "all"}`;
    if (action) return;
    action = key;
    try {
      const name = provider(account.providerId)?.name ?? account.providerId;
      // A whole-account check runs every capability side by side and stops after 30 seconds; only a streaming check
      // on its own times a real play.
      const pending = toast.progress(
        capability
          ? `Checking ${name} ${checkName(capability)}…${capability === "streaming" ? " Playing a sample can take a minute." : ""}`
          : `Checking ${name}…`,
      );
      const result = await sources.test(account, capability).finally(() => toast.dismiss(pending));
      testResults = { ...testResults, [key]: result };
      const passed = result.healthy ?? result.success;
      const parts =
        result.capabilities?.length && !capability
          ? workSplit(result.capabilities.map(item => ({ ...item, ready: item.health === "healthy" })))
          : null;
      let message = capability
        ? `${name} ${checkName(capability)} ${passed ? "works" : "isn't working"}.`
        : parts && (parts.working.length || parts.failing.length || parts.paused.length)
          ? `${name}: ${workSentence(parts.working, parts.failing, parts.paused)}`
          : `${name} ${passed ? "works" : "isn't working"}.`;
      if (result.seekRung)
        message += ` Playback: ${humanize(result.seekRung)}${result.sampleBytes ? ` (${countLabel(result.sampleBytes, "byte")} sampled)` : ""}.`;
      if (result.reasonCode) message += ` ${diagnosticFailureMessage({ ...result, capability })}`;
      // Only paused or neutral results: say that, never "isn't working".
      const pausedOnly = Boolean(parts?.paused.length && !parts.failing.length);
      if (pausedOnly) {
        const retryAt = result.capabilities?.find(item => item.retryAt)?.retryAt;
        checkNotification(key, `${name}: ${workSentence(parts!.working, [], parts!.paused, retryAt)}`, "info");
      } else if (diagnosticIsNeutral(result))
        checkNotification(key, diagnosticFailureMessage({ ...result, capability }), "info");
      else checkNotification(key, message, (result.healthy ?? result.success) ? "success" : "error");
      await refresh();
      return result;
    } catch (cause) {
      checkNotification(key, diagnosticError(cause, capability ?? "connection"), "error");
    } finally {
      action = "";
    }
  }

  async function testWithoutAccount(source: ProviderDefinition, capability: string) {
    const key = `${source.id}:${capability}`;
    if (action) return;
    action = key;
    try {
      const pending = toast.progress(
        `Checking ${source.name} ${checkName(capability)}…${capability === "streaming" ? " Playing a sample can take a minute." : ""}`,
      );
      const result = await sources.testWithoutAccount(source.id, capability).finally(() => toast.dismiss(pending));
      testResults = { ...testResults, [key]: result };
      const passed = result.healthy ?? result.success ?? false;
      if (diagnosticIsNeutral(result))
        checkNotification(key, diagnosticFailureMessage({ ...result, capability }), "info");
      else
        checkNotification(
          key,
          `${source.name} ${checkName(capability)} ${passed ? "works" : "isn't working"}.${result.reasonCode ? ` ${diagnosticFailureMessage({ ...result, capability })}` : ""}`,
          passed ? "success" : "error",
        );
      await refresh();
    } catch (cause) {
      checkNotification(key, diagnosticError(cause, capability ?? "connection"), "error");
    } finally {
      action = "";
    }
  }

  async function measure(account: ProviderAccount) {
    const key = `${account.id}:cts`;
    if (action) return;
    action = key;
    try {
      const pending = toast.progress(
        `Measuring ${provider(account.providerId)?.name ?? account.providerId} click-to-stream… This can take a few minutes.`,
      );
      const result = await sources.deepStream(account.providerId, account.id).finally(() => toast.dismiss(pending));
      testResults = {
        ...testResults,
        [key]: {
          ...result,
          latencyMs: result.clickToStreamMilliseconds ?? result.latencyMs,
        },
      };
      const passed = result.succeeded ?? result.healthy ?? result.success ?? false;
      const message = passed
        ? `${provider(account.providerId)?.name ?? account.providerId} click-to-stream measured${result.seekRung ? `: ${humanize(result.seekRung)}` : ""}.`
        : diagnosticFailureMessage(result);
      toast.show(message, passed ? "success" : diagnosticIsNeutral(result) ? "info" : "error");
      await refresh();
    } catch (cause) {
      const message = diagnosticError(cause);
      toast.error(message);
    } finally {
      action = "";
    }
  }

  async function measureSource(item: ProviderDefinition) {
    const key = `${item.id}:cts`;
    if (action) return;
    action = key;
    try {
      const pending = toast.progress(`Measuring ${item.name} click-to-stream… This can take a few minutes.`);
      const result = await sources.deepStream(item.id).finally(() => toast.dismiss(pending));
      const passed = result.succeeded ?? result.healthy ?? result.success ?? false;
      toast.show(
        passed ? `${item.name} click-to-stream measured.` : diagnosticFailureMessage(result),
        passed ? "success" : diagnosticIsNeutral(result) ? "info" : "error",
      );
      await refresh();
    } catch (cause) {
      toast.error(diagnosticError(cause));
    } finally {
      action = "";
    }
  }

  async function remove() {
    if (!removal || action) return;
    action = removal.id;
    try {
      await sources.remove(removal.id);
      removeOpen = false;
      if (focusAccount === removal.id) closePanel();
      await completed(`${removal.sourceDisplayName || removal.displayName} removed.`);
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "The saved connection could not be removed.");
    } finally {
      action = "";
    }
  }

  onMount(() => {
    try {
      search = localStorage.getItem("allstarr.sources.search") ?? "";
      kind = localStorage.getItem("allstarr.sources.kind") ?? "all";
    } catch {
      /* use the default filters */
    }
    void refresh();
    const unsubscribe = liveUpdates.subscribe(update => {
      if (sourceUpdateNeedsRefresh(update)) scheduleRefresh();
    });
    return () => {
      unsubscribe();
      refreshScheduler.cancel();
    };
  });
  $effect(() => {
    try {
      localStorage.setItem("allstarr.sources.search", search);
      localStorage.setItem("allstarr.sources.kind", kind);
    } catch {
      /* filters work without storage */
    }
  });
</script>

{#snippet sourceUseAndFacts(source: ProviderDefinition)}
  <SourceUseSettings
    providerId={source.id}
    {administrator}
    onSaved={refresh}
    onUndo={(providerId, run) => (sourceUndo = { providerId, run })}
  />
  {@const plays = playsMusic(source)}
  {@const signIns = signInsFor(source.id)}
  <!-- Only facts that apply: sound quality and start time for services that play music, accounts where anyone signs in. -->
  <dl class="source-facts">
    {#if plays}<dt>Quality</dt>
      <dd>{qualityOf(source.id) || "Not measured yet"}</dd>{/if}
    <dt>Score</dt>
    <dd>{scoreOf(source.id) ?? "Not measured yet"}</dd>
    {#if signIns.length || sourceNeedsAccount(source)}<dt>Accounts</dt>
      <dd>
        {#if signIns.length}{signIns.filter(account => account.enabled).length} of {signIns.length} on{:else}None{/if}
      </dd>{/if}
    {#if plays}<dt>Start time</dt>
      <dd>
        {sourceStartTimeLabel(
          measurements.find(item => item.providerId === source.id),
          scores.find(item => item.providerId.toLowerCase() === source.id.toLowerCase()),
        )}
      </dd>{/if}
  </dl>
{/snippet}

{#snippet accountItems(account: ProviderAccount)}
  <DropdownMenu.Item
    class="bits-menu-item"
    onSelect={() => (window.location.hash = servicePath(account.providerId, account.id))}
  >
    Account details
  </DropdownMenu.Item>
  {#if account.canManage && editsSignIn(account)}<DropdownMenu.Item
      class="bits-menu-item"
      onSelect={() => configure(account)}
    >
      Edit sign-in
    </DropdownMenu.Item>{/if}
  {#if account.canChangeAudience}<DropdownMenu.Item class="bits-menu-item" onSelect={() => manageAccess(account)}>
      Edit access
    </DropdownMenu.Item>{/if}
  {#if administrator && account.canManage && !account.leftover}<DropdownMenu.Item
      class="bits-menu-item"
      onSelect={() => void test(account)}
    >
      Check again
    </DropdownMenu.Item>{/if}
  {#if account.canManage && !account.leftover}<DropdownMenu.Item
      class="bits-menu-item"
      onSelect={() => void toggle(account)}
    >
      {account.enabled ? "Turn off" : "Turn on"}
    </DropdownMenu.Item><DropdownMenu.Separator /><DropdownMenu.Item
      class="bits-menu-item danger-item"
      onSelect={() => {
        removal = account;
        removeOpen = true;
      }}
    >
      Remove…
    </DropdownMenu.Item>{/if}
{/snippet}

{#snippet accountMenu(group: ProviderAccount[], label: string)}
  <DropdownMenu.Root>
    <DropdownMenu.Trigger
      class="icon-button"
      aria-label={`Actions for ${group.length > 1 ? `${label} accounts` : group[0].displayName}`}
      disabled={Boolean(action)}
    >
      <MoreHorizontal size={18} aria-hidden="true" />
    </DropdownMenu.Trigger>
    <DropdownMenu.Portal>
      <DropdownMenu.Content preventScroll={false} class="bits-menu" sideOffset={6} align="end">
        {#if group.length === 1}{@render accountItems(group[0])}
        {:else}{#each group as item, index (item.id)}{#if index}<DropdownMenu.Separator />{/if}<DropdownMenu.Group>
              <DropdownMenu.GroupHeading class="bits-menu-heading">
                {item.displayName}
              </DropdownMenu.GroupHeading>{@render accountItems(item)}
            </DropdownMenu.Group>{/each}{/if}
      </DropdownMenu.Content>
    </DropdownMenu.Portal>
  </DropdownMenu.Root>
{/snippet}

{#snippet accountList()}
  {#if filteredAccounts.length}
    <div class="accounts-table-wrap">
      <table class="accounts-table" aria-label="Accounts">
        <thead>
          <tr>
            <th>Account</th><th class="shared-column">Who can use it</th><th>State</th><th>
              <span class="sr-only">Actions</span>
            </th>
          </tr>
        </thead><tbody>
          {#each filteredAccounts as account (account.id)}
            {@const name = providerDisplayName(providers, account.providerId)}
            {@const definition = provider(account.providerId)}
            {@const state = accountState(account)}
            {@const detail = [
              accountDisplayLabel(account, name),
              definition?.implementationOrigin === "extension" ? "Extension" : "",
              account.creatorDisplayName && account.scope === "Shared" ? `added by ${account.creatorDisplayName}` : "",
            ]
              .filter(Boolean)
              .join(" · ")}
            <tr class:account-selected={focusAccount === account.id} id={`connection-${account.id}`}>
              <td data-label="Account">
                <a
                  class="account-opener"
                  href={servicePath(account.providerId, account.id)}
                  data-sveltekit-keepfocus
                  data-sveltekit-noscroll
                  aria-label={`Open ${name} account${detail ? `, ${detail}` : ""}`}
                >
                  <ProviderArtwork id={account.providerId} {definition} decorative /><span class="account-name">
                    <strong>{name}</strong>{#if detail}<small>{detail}</small>{/if}
                  </span>
                </a>
              </td>
              <td data-label="Who can use it">{account.leftover ? "" : accountAudience(account, currentUserId)}</td>
              <td data-label="State">
                <StatePill tone={sourceWordTone(state)} text={state} />{#if state.endsWith(" waiting")}<small
                    class="waiting-detail"
                  >
                    {waitingDetail([account])}
                  </small>{:else if account.retryAt && state !== "Working"}<small class="waiting-detail">
                    {retryLine(account.retryAt)}
                  </small>{:else if !account.enabled && importReasons[account.providerId.toLowerCase()]}<small
                    class="waiting-detail"
                  >
                    Left off after the Allstarr 2 import: {importReasons[account.providerId.toLowerCase()]}
                  </small>{/if}
              </td>
              <td>
                <div class="account-menus">
                  {#if account.canManage || account.canChangeAudience}{@render accountMenu([account], name)}{:else}<span
                      class="muted"
                    >
                      Read only
                    </span>{/if}
                </div>
              </td>
            </tr>
          {/each}
        </tbody>
      </table>
    </div>
  {:else}<EmptyState
      title={listedAccounts.length ? "No accounts in this view" : "No accounts connected"}
      description={listedAccounts.length
        ? "Try a different search."
        : "Connect an account to use your subscriptions and send listens."}
    />{/if}
{/snippet}

{#snippet checkRow(
  label: string,
  check: Omit<SourceCheck, "id">,
  result?: ConnectivityResult,
  onTest?: () => void,
  canTest = false,
  testKey = "",
  onTry?: () => void,
  signInBanner = false,
)}
  {@const guide = check.ready ? null : checkGuide(check.reasonCode)}
  {@const apple = check.reasonCode === "apple-download-sign-in-required"}
  {@const pausedUntil = isPausedCheck(check)
    ? ((check as ProviderHealth).retryAt ?? (check as ProviderHealth).automaticRetryAt)
    : null}
  <li class="service-check">
    <span class="service-check-name">{label}</span>
    <span class="service-check-status"><Badge state={checkStatusState(check)}>{checkStatusLabel(check)}</Badge></span>
    {#if result?.bars != null}<ConnectivityBars
        bars={(result.healthy ?? result.success) ? result.bars : 0}
        latency={result.latencyMs}
      />{:else}<span></span>{/if}
    {#if (canTest && onTest) || onTry}
      <span class="service-check-actions">
        {#if canTest && onTest}<Button
            variant="secondary"
            size="sm"
            class={onTry ? "rounded-e-none" : ""}
            disabled={Boolean(action)}
            onclick={onTest}
          >
            {action && action === testKey ? "Testing…" : "Test"}
          </Button>{/if}
        {#if onTry}<Button
            variant="secondary"
            size="sm"
            class={canTest && onTest ? "rounded-s-none px-1.5" : ""}
            aria-label={`Open ${label} tests`}
            title={`Open ${label} tests`}
            onclick={onTry}
          >
            {#if canTest && onTest}<ChevronRight aria-hidden="true" />{:else}Test<ChevronRight
                aria-hidden="true"
              />{/if}
          </Button>{/if}
      </span>
    {:else}<span></span>{/if}
    <!-- Sign-in problems are explained once, in the account's banner. -->
    {#if (guide && !(guide.signIn && signInBanner)) || apple}<p class="service-check-reason">
        {#if guide && !(guide.signIn && signInBanner)}{pausedUntil
            ? retryLine(pausedUntil)
            : guide.step}{#if guide.signIn}{" "}<button type="button" class="text-button" onclick={() => goToSignIn()}>
              Sign in
            </button>{/if}{/if}{#if apple}{#if administrator}<button
              type="button"
              class="text-button"
              onclick={() => (appleDownloadOpen = true)}
            >
              Open step 2: Apple Music sign-in
            </button>{:else}<a href="#/sources/services/apple-musickit">See step 2: Apple Music sign-in</a>{/if}{/if}
      </p>{/if}
  </li>
{/snippet}

{#snippet serverFields(source: ProviderDefinition, fields: ConfigField[])}
  {#each fields as field}
    <div
      class="settings-row setting-field"
      class:read-only={field.readOnly ||
        field.ownership === "deployment" ||
        (source.id === "apple-musickit" &&
          (config.appleDownload as { endpointManagedByDeployment?: boolean })?.endpointManagedByDeployment)}
    >
      <div>
        <label for={field.key}>
          <strong>{source.id === "apple-musickit" ? "Optional playback gateway URL" : field.label}</strong>
        </label>{#if source.id === "apple-musickit"}<small>
            {(config.appleDownload as { endpointManagedByDeployment?: boolean })?.endpointManagedByDeployment
              ? "Configured by deployment."
              : "Leave blank to use the bundled gateway."}
          </small>{:else if field.helpText}<small>
            {field.helpText}
          </small>{/if}{#if field.ownership === "deployment"}<small>Deployment-owned</small>{/if}
      </div>
      {#if field.readOnly || field.ownership === "deployment" || (source.id === "apple-musickit" && (config.appleDownload as { endpointManagedByDeployment?: boolean })?.endpointManagedByDeployment)}
        <output>
          <LockKeyhole size={14} aria-label="Managed by deployment" />
          {field.sensitive ? "Stored" : String(fieldValue(config, field))}
        </output>
      {:else if field.type === "select"}
        <SelectField
          name={field.key}
          label={source.id === "apple-musickit" ? "Optional playback gateway URL" : field.label}
          value={field.sensitive ? "" : String(fieldValue(config, field))}
          options={field.options ?? []}
          disabled={Boolean(action)}
          onchange={value => void saveServerValue(field, value)}
        />
      {:else if field.type === "toggle"}
        <span class="settings-toggle">
          <Checkbox
            id={field.key}
            name={field.key}
            checked={Boolean(fieldValue(config, field))}
            disabled={Boolean(action)}
            onCheckedChange={value => void saveServerValue(field, String(value))}
          />
        </span>
      {:else}
        <div class="source-setting-control">
          <input
            id={field.key}
            name={field.key}
            type={field.sensitive
              ? "password"
              : field.type === "number"
                ? "number"
                : field.type === "url"
                  ? "url"
                  : "text"}
            value={field.sensitive ? "" : String(fieldValue(config, field))}
            min={field.min ?? undefined}
            max={field.max ?? undefined}
            required={field.required}
            autocomplete="off"
            disabled={Boolean(action)}
            onchange={event => {
              if (event.currentTarget.checkValidity()) void saveServerValue(field, event.currentTarget.value);
            }}
          />
          {#if field.defaultValueJson != null && !field.sensitive}
            <Button
              type="button"
              variant="secondary"
              size="sm"
              disabled={Boolean(action)}
              aria-label={`Reset ${field.label} to default`}
              onclick={event => resetServerField(event, field)}
            >
              Reset to default
            </Button>
          {/if}
        </div>
      {/if}
    </div>
  {/each}
{/snippet}

{#snippet servicePage(source: ProviderDefinition)}
  {@const allAccounts = providerAccounts(source.id)}
  <!-- An account's own panel shows only that account; the service panel shows them all. -->
  {@const sourceAccounts = panelAccount ? allAccounts.filter(account => account.id === panelAccount.id) : allAccounts}
  {@const inUse = allAccounts.filter(account => !account.leftover)}
  {@const fields = accountSettings(source)}
  <!-- Some settings are used once to sign in and never kept, so there is nothing to show for them afterwards. -->
  {@const shownFields = fields.filter(field => !(source.id === "lastfm" && field.key === "password"))}
  {@const streams = source.categories?.some(item => item.toLowerCase() === "streaming") ?? false}
  {@const nothingToSignIn = automaticOnly(source) && !fields.length && !source.usesSignedSession}
  {@const usesAccounts = sourceNeedsAccount(source) || fields.length > 0 || sourceAccounts.length > 0}
  <section class="service-page service-advanced" aria-label={`${source.name} settings and tests`}>
    <p class="service-description">{sourcePurpose(source)}</p>
    <div class="panel-secondary-actions">
      {#if administrator && streams && !sourceNeedsAccount(source) && !inUse.length}<Button
          variant="outline"
          size="sm"
          disabled={Boolean(action)}
          onclick={() => void measureSource(source)}
        >
          Measure start time
        </Button>{/if}
      {#if canConnectAccounts && usesAccounts && !nothingToSignIn && !panelAccount}<Button
          variant="outline"
          size="sm"
          onclick={() => {
            connectProviderId = source.id;
            connectOpen = true;
          }}
        >
          Connect account
        </Button>{/if}
    </div>
    {#if source.id === "spicylyrics"}
      <section class="settings-card" aria-label="SpicyLyrics setup">
        <div class="settings-row">
          <div>
            <strong>Connect a free server key</strong>
            <small>
              Create your own key, then choose Connect account. Allstarr stores the key encrypted. Testing needs only a
              Spotify track link.
            </small>
          </div>
          <Button
            variant="secondary"
            href="https://developers.spicylyrics.org/docs/keys"
            target="_blank"
            rel="noopener noreferrer"
          >
            Get a free API key
          </Button>
        </div>
      </section>
    {/if}

    {#if usesAccounts}
      <section class="settings-card service-accounts" aria-labelledby="service-accounts-title">
        <header>
          <div>
            <h3 id="service-accounts-title">
              {panelAccount ? "This account" : automaticOnly(source) ? "Connection" : "Accounts"}
            </h3>
            <!-- An automatic connection says what it is on its own card. -->
            {#if !automaticOnly(source) && !panelAccount}<small>
                {sourceNeedsAccount(source)
                  ? "This service needs an account to work."
                  : "Optional accounts unlock more of this service."}
              </small>{/if}
          </div>
        </header>
        {#each sourceAccounts as account (account.id)}
          {@const capabilities = health.filter(item => item.providerAccountId === account.id)}
          {@const accountCts = measurements.find(item => item.providerAccountId === account.id)}
          {@const signInNeeded = accountSignIn(account, capabilities)}
          {@const word = accountState(account)}
          {#if account.leftover}
            <article
              class="service-account leftover"
              id={`connection-${account.id}`}
              class:focused={account.id === focusAccount}
            >
              <header>
                <span class="service-account-title">
                  <strong>{accountDisplayLabel(account, source.name) || source.name}</strong>
                  <small>{leftoverReasons[account.leftoverReason ?? ""] ?? "Allstarr doesn't use it."}</small>
                </span>
                <StatePill tone="neutral" text="Not used" />
              </header>
              {#if account.canManage}<div class="service-account-actions">
                  <Button
                    variant="outline"
                    size="sm"
                    disabled={Boolean(action)}
                    onclick={() => {
                      removal = account;
                      removeOpen = true;
                    }}
                  >
                    Remove…
                  </Button>
                </div>{/if}
            </article>
          {:else}
            {@const pkg = sessionPackage(account)}
            {@const session = provider(account.providerId)?.usesSignedSession}
            <article
              class="service-account"
              id={`connection-${account.id}`}
              class:focused={account.id === focusAccount}
            >
              <header>
                <span class="service-account-title">
                  <strong>
                    {account.automatic
                      ? "Automatic connection"
                      : accountDisplayLabel(account, source.name) || source.name}
                  </strong>
                  <small>
                    {account.automatic
                      ? session
                        ? `Allstarr made it for the extension · ${accountAudience(account, currentUserId)}`
                        : "Allstarr connects to this service by itself. There's nothing to sign in to."
                      : accountOwnershipLabel(account, currentUserId, false)}
                  </small>
                </span>
                <span class="service-account-state">
                  <StatePill tone={sourceWordTone(word)} text={word} />
                  {#if account.canChangeAudience || (account.canManage && !panelAccount)}
                    <DropdownMenu.Root>
                      <DropdownMenu.Trigger
                        class="icon-button"
                        disabled={Boolean(action)}
                        aria-label={`Actions for ${account.displayName}`}
                      >
                        <MoreHorizontal size={18} aria-hidden="true" />
                      </DropdownMenu.Trigger>
                      <DropdownMenu.Portal>
                        <DropdownMenu.Content preventScroll={false} class="bits-menu" sideOffset={6} align="end">
                          {#if account.canChangeAudience}<DropdownMenu.Item
                              class="bits-menu-item"
                              onSelect={() => manageAccess(account)}
                            >
                              Edit access
                            </DropdownMenu.Item>{/if}
                          <!-- In an account's own panel its switch and Remove sit in the panel itself. -->
                          {#if account.canManage && !panelAccount}<DropdownMenu.Item
                              class="bits-menu-item"
                              disabled={Boolean(action)}
                              onSelect={() => void toggle(account)}
                            >
                              {account.enabled ? "Turn off" : "Turn on"}
                            </DropdownMenu.Item><DropdownMenu.Separator /><DropdownMenu.Item
                              class="bits-menu-item danger-item"
                              disabled={Boolean(action)}
                              onSelect={() => {
                                removal = account;
                                removeOpen = true;
                              }}
                            >
                              Remove
                            </DropdownMenu.Item>{/if}
                        </DropdownMenu.Content>
                      </DropdownMenu.Portal>
                    </DropdownMenu.Root>
                  {/if}
                </span>
              </header>
              <!-- With one account the service's summary already says what works from its checks; several accounts, an
                account's own panel, or an account known only by its summary say it on the card. -->
              {#if account.enabled && (inUse.length > 1 || panelAccount || !capabilities.length) && accountWork(account, capabilities)}
                <p class="service-account-work">{accountWork(account, capabilities)}</p>
              {/if}
              {#if pkg && account.enabled}
                {#await import("$lib/components/ExtensionSessionPanel.svelte") then { default: ExtensionSessionPanel }}
                  <ExtensionSessionPanel
                    item={pkg}
                    accountId={account.id}
                    canManage={account.canManage}
                    onchanged={refreshAndFollow}
                  />
                {/await}
              {:else if session && account.session && account.enabled}
                <p class="extension-session-state">
                  <strong>Sign-in</strong>
                  <span>{sessionLine(account)}</span>
                </p>
              {/if}
              {#if signInNeeded && account.enabled}
                <div class="account-sign-in" role="status">
                  <LockKeyhole size={20} aria-hidden="true" />
                  <div><strong>{signInNeeded.title}</strong> <small>{signInNeeded.detail}</small></div>
                  {#if account.canManage}<Button size="sm" onclick={() => signIn(account)}>Sign in</Button>{/if}
                </div>
              {/if}
              {#if capabilities.length}
                <ul class="service-checks" aria-label={`Checks for ${account.displayName}`}>
                  {#each capabilities as capability}
                    {@render checkRow(
                      checkName(capability.capability),
                      capability,
                      testResults[`${account.id}:${capability.capability}`],
                      () => void test(account, capability.capability),
                      administrator && capability.canTest && account.canManage && account.enabled,
                      `${account.id}:${capability.capability}`,
                      administrator &&
                        account.canManage &&
                        account.enabled &&
                        tryable.has(capability.capability.toLowerCase())
                        ? () => openTry(source, account, capability.capability)
                        : undefined,
                      Boolean(signInNeeded) || Boolean(pkg),
                    )}
                  {/each}
                </ul>
              {/if}
              {#if capabilities.some(item => item.reasonCode === "apple-web-token-unavailable")}
                <p class="service-note" role="status">
                  Apple's web-player token couldn't be fetched. Run this account's test again later.
                </p>
              {/if}
              {#if shownFields.length || accountCts}
                <dl class="service-settings">
                  {#each shownFields as field}
                    <div>
                      <dt>{field.label}</dt>
                      <dd>{accountSettingValue(account, field)}</dd>
                    </div>
                  {/each}
                  {#if accountCts}<div>
                      <dt>Click to stream</dt>
                      <dd>{ctsMeasurementLabel(accountCts)} · {relativeTime(accountCts.testedAt)}</dd>
                    </div>{/if}
                </dl>
              {/if}
              {#if account.providerId === "spotify" && account.scope === "Personal" && account.enabled && account.ownerUserId === currentUserId}
                <Button variant="secondary" href={`#/library/import?account=${encodeURIComponent(account.id)}`}>
                  Move your Spotify collection
                </Button>
              {/if}
              {#if (administrator && account.canManage && streams) || (account.canManage && editsSignIn(account))}
                <div class="service-account-actions">
                  {#if administrator && account.canManage && streams}<Button
                      variant="secondary"
                      size="sm"
                      disabled={!account.enabled || Boolean(action)}
                      onclick={() => void measure(account)}
                    >
                      {action === `${account.id}:cts` ? "Measuring…" : "Measure playback start"}
                    </Button>{/if}
                  {#if account.canManage && editsSignIn(account)}<Button
                      variant="text"
                      size="sm"
                      onclick={() => configure(account)}
                    >
                      Edit sign-in
                    </Button>{/if}
                </div>
              {/if}
            </article>
          {/if}
        {:else}
          <p class="service-empty">
            No accounts connected yet.{#if fields.length}{" "}These settings are saved with an account.{/if}
          </p>
        {/each}
      </section>
    {/if}

    {#if !panelAccount && ["lastfm", "listenbrainz", "multi-scrobbler", "koito"].includes(source.id)}
      {#key source.id}{#await import("$lib/components/SourceDeliveryGroups.svelte") then { default: SourceDeliveryGroups }}<SourceDeliveryGroups
            {administrator}
            {accounts}
            targetId={source.id}
            onConfigure={configure}
          />{/await}{/key}
    {/if}

    {#if (source.runtimeCapabilities ?? []).length && !sourceAccounts.length}
      <section class="settings-card" aria-labelledby="service-checks-title">
        <header>
          <div>
            <h3 id="service-checks-title">Checks</h3>
            <small>What this service can do right now.</small>
          </div>
        </header>
        <ul class="service-checks">
          {#each groupSourceChecks(source.runtimeCapabilities ?? []) as group}
            {@const check = group.checks[0]}
            {@const single = group.checks.length === 1}
            {@render checkRow(
              group.label,
              check,
              testResults[`${source.id}:${check.id}`],
              () => void testWithoutAccount(source, check.id),
              administrator && single && Boolean(check.canTest),
              `${source.id}:${check.id}`,
              administrator && single && tryable.has(check.id.toLowerCase())
                ? () => openTry(source, null, check.id)
                : undefined,
            )}
          {/each}
        </ul>
        {#if (source.runtimeCapabilities ?? []).some(item => item.reasonCode === "apple-download-gateway-update-required")}
          <p class="service-note" role="status">
            The Apple download gateway runs an older version than Allstarr supports. Update the gateway, then refresh
            this page. Catalog and playlists keep working meanwhile.
          </p>
        {/if}
      </section>
    {/if}

    {#if source.id === "apple-musickit"}
      <section class="settings-card apple-checklist" aria-label="Apple Music setup">
        <header>
          <div>
            <h3>Apple Music setup</h3>
            <small>Use the same Apple account for steps 1 and 2.</small>
          </div>
        </header>
        <ol>
          <li>
            <div>
              <strong>1. Apple Music account</strong>
              <p>Media User Token and storefront enable catalog, search and playlists.</p>
              <Badge
                state={!appleAccount
                  ? "suggested"
                  : !appleAccount.secret.configured || appleAccount.secret.revoked
                    ? "degraded"
                    : "healthy"}
              >
                {!appleAccount
                  ? "Not connected"
                  : !appleAccount.secret.configured || appleAccount.secret.revoked
                    ? "Sign in needed"
                    : `Connected (${String(appleAccount.configuration?.storefront || "us")})`}
              </Badge>
            </div>
          </li>
          <li id="apple-playback-sign-in">
            <div>
              <strong>2. Apple Music sign-in for playback</strong>
              <p>The Apple ID session enables streaming, downloads and synced lyrics.</p>
              <Badge state={appleStatus?.logged_in ? "healthy" : "suggested"}>{appleSessionLabel}</Badge>
              {#if appleStatus?.account?.maskedIdentifier}<p>
                  Signed-in account: {appleStatus.account.maskedIdentifier}
                </p>{/if}
              {#if appleLoginState.includes("mismatch")}<p class="notice-error">
                  Use the same Apple account for steps 1 and 2, then test again.
                </p>{/if}
              {#if appleStatusError}<p class="service-note">{appleStatusError}</p>{/if}
            </div>
            {#if administrator}<Button variant="secondary" onclick={() => (appleDownloadOpen = true)}>
                {appleStatus?.logged_in ? "Manage Apple Music sign-in" : "Sign in to Apple Music"}
              </Button>{/if}
          </li>
        </ol>
      </section>
    {/if}

    {#if (source.connectionKind === "operator_managed" || source.id === "apple-musickit") && source.configSchema?.length}
      {#if administrator}
        <form
          class="settings-card source-configuration-form"
          aria-label={`${source.name} settings`}
          onsubmit={event => {
            event.preventDefault();
            if (document.activeElement instanceof HTMLInputElement) document.activeElement.blur();
          }}
        >
          <header>
            <div>
              <h3>Server settings</h3>
              <small>Shared by everyone. Changes save as you make them.</small>
            </div>
          </header>
          {#if source.id === "apple-musickit"}
            <AdvancedFold label="Advanced server settings">
              {@render serverFields(source, source.configSchema ?? [])}
            </AdvancedFold>
          {:else}
            {@const fields = sourceServerFields(source)}
            {@render serverFields(source, fields.standard)}
            {#if fields.advanced.length}<AdvancedFold>
                {@render serverFields(source, fields.advanced)}
              </AdvancedFold>{/if}
          {/if}
        </form>
      {:else}
        <p class="service-empty">Only an administrator can change this service's server settings.</p>
      {/if}
    {/if}

    {#if administrator}{#await import("$lib/components/ExtensionsView.svelte") then { default: ExtensionsView }}<ExtensionsView
          view="package"
          extensionId={source.id}
          onchanged={refreshAndFollow}
        />{/await}{/if}
  </section>
{/snippet}

{#if loading}
  <section aria-label={accountsPage ? "Loading Accounts" : "Loading Services"} aria-busy="true">
    <RowsSkeleton count={6} />
  </section>
{:else if !schema}
  <ErrorState
    {administrator}
    title={`${accountsPage ? "Accounts" : "Services"} could not be loaded`}
    detail={error}
    onretry={refresh}
  />
{:else}
  <section class="sources-redesign" class:panel-open={Boolean(pageId)} aria-busy={refreshing}>
    <header class="sources-heading">
      <h2 class="sr-only">{accountsPage ? "Accounts" : "Services"}</h2>
      <PageStatus
        separated={accountsPage}
        label={accountsPage ? "Accounts status" : "Services status"}
        items={accountsPage
          ? [
              { label: countLabel(listedAccounts.length, "account") },
              ...(deliverySummary.waiting
                ? [{ label: `${countLabel(deliverySummary.waiting, "listen")} waiting`, tone: "warn" as const }]
                : []),
              ...(deliverySummary.unsendable
                ? [
                    {
                      label: `${countLabel(deliverySummary.unsendable, "listen")} can't be sent`,
                      tone: "stop" as const,
                      href: "#/sources/accounts?section=scrobble-problems",
                    },
                  ]
                : []),
            ]
          : [
              // Only sources whose checks pass count as working; "Not checked yet" claims nothing.
              {
                label: `${counts.working} of ${mySources.length} working`,
              },
              ...(needsSetup.length
                ? [{ label: `${countLabel(needsSetup.length, "needs", "need")} a look`, tone: "stop" as const }]
                : []),
              // Song details and lyrics services work without any account; say so when none of the sources plays music.
              ...(mySources.length && !counts.playing.length
                ? [{ label: "None plays music you don't own yet", tone: "info" as const }]
                : []),
            ]}
      />
      <div class="sources-heading-actions">
        <RefreshButton
          onrefresh={async () => {
            await refresh();
            if (accountsPage) deliveryRefresh++;
          }}
        />
        {#if accountsPage}{#if canConnectAccounts}<Button
              onclick={() => {
                connectProviderId = "";
                connectOpen = true;
              }}
            >
              <Plus size={16} aria-hidden="true" />Connect account
            </Button>{/if}
        {:else if administrator}<Button onclick={() => (addSourceOpen = true)}>
            <PackagePlus size={16} aria-hidden="true" />Add extension
          </Button>{/if}
      </div>
    </header>
    {#if error}<ErrorState
        {administrator}
        title="Source readiness may be stale."
        detail={error}
        onretry={refresh}
      />{/if}
    {#if accountsPage}
      <div id="scrobble-problems" bind:this={deliverySection} tabindex="-1">
        {#await import("$lib/components/SourceDeliveryGroups.svelte") then { default: SourceDeliveryGroups }}<SourceDeliveryGroups
            {administrator}
            {accounts}
            showRefresh={false}
            onConfigure={configure}
            refreshKey={String(deliveryRefresh)}
            onloaded={(items, complete) => {
              deliveries = items;
              deliveryCountComplete = complete;
            }}
            onchanged={() => deliveryRefresh++}
          />{/await}
      </div>
      <PlaylistConsent {backend} {administrator} focus={initialSection === "playlist-editing"} />
      <SearchField hiddenLabel bind:value={search} label="Search accounts" placeholder="Search accounts" />
      {@render accountList()}
      <p class="source-filter-note">
        Personal accounts belong to one person; shared accounts work for everyone. Passwords and tokens are never shown
        again after you save them.
      </p>
    {:else}
      <div class="source-toolbar">
        <FilterSegments
          storageKey="allstarr.sources.filter"
          label="Filter sources"
          bind:value={listFilter}
          options={[
            { id: "attention", label: "Needs a look", count: needsSetup.length },
            { id: "in-use", label: "In use", count: mySources.length },
            { id: "off", label: "Off", count: offSources.length },
            { id: "all", label: "All", count: providers.length },
          ]}
        />
        <SearchField hiddenLabel bind:value={search} label="Search sources" placeholder="Search sources" />
        <SelectField
          bind:value={kind}
          label="Source kind"
          options={[{ value: "all", label: "All kinds" }, ...kinds.map(value => ({ value, label: humanize(value) }))]}
        />
      </div>
      <div class="service-rows" role="list" aria-label="Services" data-sveltekit-keepfocus data-sveltekit-noscroll>
        {#each filteredSources as item (item.id)}
          <div class="source-row" role="listitem">
            <ItemRow
              title={item.name}
              subtitle={sourceFact(item)}
              href={servicePath(item.id)}
              actionLabel={`Open ${item.name}`}
              selected={pageId === item.id}
              attention={needsSetup.includes(item)}
            >
              {#snippet leading()}<ProviderArtwork id={item.id} definition={item} decorative />{/snippet}
              {#snippet pill()}<StatePill tone={sourceTone(item)} text={sourceLabel(item)} />{/snippet}
            </ItemRow>
          </div>
        {:else}<EmptyState
            title={providers.length ? "No sources in this view" : "No services connected"}
            description={providers.length
              ? "Choose another filter or search for a source."
              : "Connect a service so Allstarr can find songs you don't have."}
          >
            {#snippet icon()}<Radio size={24} />{/snippet}
          </EmptyState>{/each}
      </div>
      {#if administrator}{#await import("$lib/components/ExtensionsView.svelte") then { default: ExtensionsView }}<ExtensionsView
            view="attention"
            extensionId={pageId}
            onchanged={refresh}
          />{/await}{/if}
    {/if}
  </section>

  {#if pageId}
    {#await import("$lib/components/patterns/SidePanel.svelte") then { default: SidePanel }}
      <SidePanel
        open={true}
        title={panelAccount
          ? providerDisplayName(providers, panelAccount.providerId)
          : (pageSource?.name ?? "Source unavailable")}
        description={panelAccount
          ? [
              panelAccount.scope === "Personal" ? "Personal account" : "Shared account",
              accountDisplayLabel(panelAccount, providerDisplayName(providers, panelAccount.providerId)),
            ]
              .filter(Boolean)
              .join(" · ")
          : pageSource
            ? `${sourceOriginLabel(pageSource)} · ${(pageSource.categories ?? []).map(humanize).join(", ")}`
            : "This source may have been removed"}
        onclose={closePanel}
        previousLabel={panelAccount ? "Previous account" : "Previous source"}
        nextLabel={panelAccount ? "Next account" : "Next source"}
        onPrevious={panelIndex > 0 ? () => panelNavigate(-1) : undefined}
        onNext={panelIndex < panelCount - 1 ? () => panelNavigate(1) : undefined}
      >
        {#snippet artwork()}<ProviderArtwork id={pageId} definition={pageSource ?? undefined} decorative />{/snippet}
        <div class="source-panel-content">
          {#if panelAccount}
            {#if ["lastfm", "listenbrainz", "multi-scrobbler", "koito"].includes(panelAccount.providerId)}
              {#await import("$lib/components/SourceDeliveryGroups.svelte") then { default: SourceDeliveryGroups }}<SourceDeliveryGroups
                  {administrator}
                  {accounts}
                  accountId={panelAccount.id}
                  onConfigure={configure}
                  refreshKey={String(deliveryRefresh)}
                  onchanged={() => deliveryRefresh++}
                />{/await}
            {/if}
            <!-- Who can use it and its settings are on the account's card below; here only who added it and when. -->
            <dl class="source-facts">
              <dt>Added by</dt>
              <dd>{panelAccount.creatorDisplayName || panelAccount.ownerDisplayName || "Allstarr"}</dd>
              <dt>Connected</dt>
              <dd>{new Date(panelAccount.createdAt).toLocaleDateString()}</dd>
            </dl>
            {#if panelAccount.canManage}
              <div class="account-send-setting">
                <div>
                  <strong>
                    {["lastfm", "listenbrainz", "multi-scrobbler", "koito"].includes(panelAccount.providerId)
                      ? "Send listens"
                      : "Use this account"}
                  </strong> <small>Turn it off without removing it</small>
                </div>
                <Switch
                  checked={panelAccount.enabled}
                  aria-label="Use this account"
                  disabled={Boolean(action)}
                  onclick={event => {
                    event.preventDefault();
                    void toggle(panelAccount);
                  }}
                />
              </div>
            {/if}
            {#if pageSource}<AdvancedFold placement="flush" class="source-more" label="Settings and tests" open>
                {@render servicePage(pageSource)}
              </AdvancedFold>{/if}
          {:else if pageSource}
            <div class="source-summary" data-tone={sourceTone(pageSource)} role="status">
              <StatePill tone={sourceTone(pageSource)} text={sourceLabel(pageSource)} />
              <p>{panelSentence(pageSource)}</p>
              {#if needsSetup.includes(pageSource) && providerHealth(pageSource.id).some(check => !check.canAttempt && check.enabled && check.supported && !isPausedCheck(check))}<p>
                  Allstarr skips what's paused here until it works again. Your other sources fill in.
                </p>{/if}
            </div>
            {#if administrator}
              {#key pageSource.id}{#await import("$lib/components/SourceHealthHistory.svelte") then { default: SourceHealthHistory }}<SourceHealthHistory
                    checksSupported={sourceHasChecks(pageSource, providerHealth(pageSource.id))}
                    providerId={pageSource.id}
                    statuses={providerHealth(pageSource.id)}
                    automatic={pageSource.useMode !== "manualOnly" && pageSource.useMode !== "off"}
                    refreshKey={JSON.stringify(providerHealth(pageSource.id))}
                    onRetryWindow={refresh}
                  >
                    {#snippet afterStrip()}{@render sourceUseAndFacts(pageSource!)}{/snippet}
                  </SourceHealthHistory>{/await}{/key}
            {:else}{@render sourceUseAndFacts(pageSource)}{/if}

            <AdvancedFold
              placement="flush"
              class="source-more"
              label="Settings, accounts and tests"
              bind:open={moreOpen}
            >
              {@render servicePage(pageSource)}
            </AdvancedFold>
          {:else}<EmptyState
              title="This source isn't available"
              description="It may have been removed or turned off."
            />{#if administrator}{#await import("$lib/components/ExtensionsView.svelte") then { default: ExtensionsView }}<ExtensionsView
                  view="package"
                  extensionId={pageId}
                  onchanged={refreshAndFollow}
                />{/await}{/if}{/if}
        </div>
        {#snippet footer()}
          {#if sourceUndo}<div class="source-setting-undo" role="status">
              <span>{providerDisplayName(providers, sourceUndo.providerId)} setting saved.</span><Button
                variant="text"
                disabled={undoing}
                onclick={() => void undoSourceSetting()}
              >
                {undoing ? "Restoring…" : "Undo"}
              </Button>
            </div>{/if}
          <div class="source-panel-footer">
            {#if panelAccount?.canManage}<Button
                variant="text"
                class="source-remove"
                onclick={() => {
                  removal = panelAccount ?? null;
                  removeOpen = true;
                }}
              >
                Remove…
              </Button>{/if}
            {#if !panelAccount && pageSource}
              {#if administrator && pageSource.implementationOrigin === "extension"}{#await import("$lib/components/ExtensionsView.svelte") then { default: ExtensionsView }}<ExtensionsView
                    view="remove"
                    extensionId={pageSource.id}
                    onchanged={refreshAndFollow}
                  />{/await}{/if}
              {#if signInsFor(pageSource.id).length && !panelAccount}<Button
                  variant="outline"
                  href="#/sources/accounts"
                >
                  Accounts
                </Button>{/if}
            {/if}
            {#if administrator && pageSource && (!panelAccount || !["lastfm", "listenbrainz", "multi-scrobbler", "koito"].includes(panelAccount.providerId))}<Button
                disabled={Boolean(action) ||
                  checkingAll ||
                  (panelAccount ? !panelAccount.canManage : !canCheckSource(pageSource))}
                onclick={() => (panelAccount ? void test(panelAccount) : void checkSource(pageSource!))}
              >
                {action || checkingAll ? "Checking…" : "Check again"}
              </Button>{/if}
          </div>
        {/snippet}
      </SidePanel>
    {/await}
  {/if}

  {#if ConnectSourceDialog}
    <ConnectSourceDialog
      bind:open={connectOpen}
      {providers}
      administrator={canManageAllAccounts}
      users={audienceUsers}
      {currentUserId}
      testConnection={administrator}
      initialProviderId={connectProviderId}
      onSaved={completed}
    />
    <ConnectSourceDialog
      bind:open={configureOpen}
      {providers}
      administrator={canManageAllAccounts}
      users={audienceUsers}
      {currentUserId}
      testConnection={administrator}
      account={selectedAccount}
      onSaved={completed}
    />
  {/if}
  {#if ProviderTryDialog && tryTarget}<ProviderTryDialog
      bind:open={tryOpen}
      provider={tryTarget.provider}
      account={tryTarget.account}
      capability={tryTarget.capability}
      searchSources={lyricSearchSources}
      providerDefinitions={providers}
    />{/if}
  {#if AppleDownloadDialog}<AppleDownloadDialog
      bind:open={appleDownloadOpen}
      onStatus={status => {
        appleRequest++;
        appleStatus = status;
        appleStatusError = "";
      }}
    />{/if}
  {#if administrator && addSourceOpen}{#await import("$lib/components/ExtensionsView.svelte") then { default: ExtensionsView }}<ExtensionsView
        view="catalog"
        bind:open={addSourceOpen}
        onchanged={refresh}
      />{/await}{/if}
  {#if AccountAccessDialog}<AccountAccessDialog
      bind:open={accessOpen}
      account={selectedAccount}
      users={audienceUsers}
      onSaved={completed}
    />{/if}

  <ConfirmDialog
    bind:open={removeOpen}
    title={`Remove ${removal?.sourceDisplayName || removal?.displayName || "this account"}?`}
    description="This account stops being used. Your listening history stays. You can connect it again later."
    confirmLabel="Remove account"
    disabled={Boolean(action)}
    closeOnConfirm={false}
    onConfirm={remove}
  />
{/if}

<style>
  :global(.bits-menu-heading) {
    padding: 0.5rem 0.7rem 0.25rem;
    color: var(--color-ink-muted);
    font-size: 0.6875rem;
    font-weight: 500;
  }
  #scrobble-problems:has(:global(.delivery-groups[hidden])) {
    display: none;
  }
  .sources-redesign {
    display: grid;
    min-width: 0;
    gap: var(--space-4);
  }
  .sources-heading {
    display: flex;
    align-items: center;
    justify-content: space-between;
    flex-wrap: wrap;
    gap: var(--space-3);
  }
  .sources-heading :global(.status-items [data-tone="stop"]),
  .sources-heading :global(.status-items [data-tone="stop"] strong) {
    color: var(--danger);
  }
  .sources-heading-actions,
  .panel-secondary-actions {
    min-width: 0;
    max-width: 100%;
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: var(--space-2);
  }
  .sources-heading-actions :global([data-slot="button"]) {
    min-width: 44px;
    min-height: 44px;
    max-width: 100%;
  }
  .source-toolbar {
    display: flex;
    min-width: 0;
    align-items: center;
    flex-wrap: wrap;
    gap: var(--space-3);
  }
  .source-toolbar :global(.search-field) {
    flex: 1;
    min-width: 10rem;
  }
  .service-rows,
  .accounts-table-wrap {
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-lg);
  }
  .accounts-table-wrap {
    container-type: inline-size;
  }
  .service-rows .source-row {
    display: block;
    padding: 0;
    border: 0;
  }
  .source-row + .source-row {
    border-top: 1px solid var(--color-edge);
  }
  .accounts-table {
    width: 100%;
    border-collapse: collapse;
    background: var(--color-panel);
    font-size: var(--text-sm);
    table-layout: fixed;
  }
  .accounts-table th:first-child {
    width: 40%;
  }
  .account-menus {
    display: flex;
    flex-wrap: wrap;
    position: relative;
    z-index: 1;
  }
  .accounts-table th:last-child {
    width: calc(44px + var(--space-3) * 2);
  }
  .accounts-table td {
    overflow-wrap: anywhere;
  }
  .accounts-table td[data-label="State"] :global(.state-pill) {
    max-width: 100%;
    white-space: normal;
  }
  .account-name {
    display: grid;
    min-width: 0;
  }
  .account-name small {
    font-size: var(--text-xs);
  }
  .account-opener strong {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .accounts-table th {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    font-weight: 500;
    text-align: left;
  }
  .accounts-table th,
  .accounts-table td {
    padding: var(--space-2) var(--space-3);
    border-bottom: 1px solid var(--color-edge);
  }
  .accounts-table tbody tr {
    position: relative;
  }
  .accounts-table tbody tr:last-child td {
    border-bottom: 0;
  }
  .accounts-table tbody tr:hover,
  .account-selected {
    background: var(--color-panel-raised);
  }
  .account-opener {
    display: flex;
    align-items: center;
    gap: var(--space-3);
    min-height: 44px;
    color: var(--color-ink);
  }
  .account-opener::after {
    position: absolute;
    inset: 0;
    content: "";
  }
  .accounts-table td:last-child {
    position: relative;
    pointer-events: none;
  }
  .accounts-table td:last-child :global(button) {
    pointer-events: auto;
  }
  .account-opener :global(.provider-art) {
    width: 28px;
    height: 28px;
    flex-shrink: 0;
  }
  .accounts-table small {
    display: block;
    color: var(--color-ink-muted);
  }
  .accounts-table .waiting-detail {
    margin-top: var(--space-1);
    font-size: var(--text-xs);
  }
  .source-filter-note,
  .muted {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .source-panel-content {
    display: grid;
    min-width: 0;
    gap: var(--space-5);
  }
  .source-summary {
    display: grid;
    gap: var(--space-2);
    border-radius: var(--radius-md);
    padding: var(--space-3);
    background: var(--color-panel-raised);
  }
  .source-summary[data-tone="stop"] {
    background: var(--md-sys-color-error-container);
    color: var(--md-sys-color-on-error-container);
  }
  .source-summary[data-tone="warn"] {
    background: var(--warning-container);
    color: var(--on-warning-container);
  }
  .source-summary[data-tone="stop"] p,
  .source-summary[data-tone="warn"] p {
    color: inherit;
  }
  .source-summary p {
    margin: 0;
    font-size: var(--text-sm);
    color: var(--color-ink-muted);
  }
  .source-facts {
    display: grid;
    grid-template-columns: minmax(0, 1fr) minmax(0, 1.5fr);
    gap: var(--space-3);
    margin: 0;
    font-size: var(--text-sm);
  }
  .source-facts dt {
    color: var(--color-ink-muted);
  }
  .source-facts dd {
    margin: 0;
    overflow-wrap: anywhere;
  }
  .source-setting-undo {
    display: flex;
    width: 100%;
    min-width: 0;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-2);
    font-size: var(--text-sm);
  }
  .source-setting-undo span {
    overflow-wrap: anywhere;
  }
  .source-panel-footer {
    display: flex;
    width: 100%;
    gap: var(--space-2);
    justify-content: flex-end;
    flex-wrap: wrap;
  }
  .source-panel-footer :global(.source-remove) {
    margin-right: auto;
    color: var(--danger);
  }
  .account-send-setting {
    display: flex;
    gap: var(--space-3);
    align-items: center;
    justify-content: space-between;
  }
  .account-send-setting strong,
  .account-send-setting small {
    display: block;
    font-size: var(--text-sm);
  }
  .account-send-setting small {
    color: var(--color-ink-muted);
  }
  .service-advanced {
    padding: var(--space-3) 0 0;
    min-width: 0;
    display: grid;
    gap: var(--space-3);
  }
  /* Each card in a service's settings is outlined like its server settings, so card padding never reads as a stray indent. */
  .service-advanced > :global(.settings-card) {
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
  }
  .service-description {
    margin: 0;
    font-size: var(--text-sm);
    color: var(--color-ink-muted);
  }
  .source-panel-content :global(.settings-row) {
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: var(--space-2);
  }
  .source-panel-content :global(.settings-card) {
    min-width: 0;
  }
  :global(.side-panel:has(.source-panel-content) .panel-controls button) {
    width: 40px;
    height: 40px;
    min-width: 40px;
    min-height: 40px;
  }
  :global(.side-panel:has(.source-panel-content) .panel-footer) {
    flex-wrap: wrap;
    gap: var(--space-2);
  }
  .source-panel-content :global(.service-account-actions) {
    flex-wrap: wrap;
  }
  /* One sign-in banner per account, in place of a sentence on every check. */
  .account-sign-in {
    display: grid;
    grid-template-columns: auto minmax(0, 1fr) auto;
    align-items: center;
    gap: var(--space-3);
    padding: var(--space-3) var(--space-4);
    border-radius: var(--radius-md);
    background: var(--warning-container);
    color: var(--on-warning-container, var(--color-ink));
  }
  .account-sign-in > div {
    display: grid;
    min-width: 0;
    gap: 2px;
  }
  .account-sign-in strong {
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .account-sign-in small {
    font-size: var(--text-xs);
    opacity: 0.9;
  }
  .source-panel-content :global(.extension-row) {
    display: flex;
    flex-wrap: wrap;
  }
  .source-panel-footer :global(.extension-remove-link) {
    margin-right: auto;
  }
  .source-panel-content :global(output) {
    display: flex;
    align-items: center;
    gap: var(--space-2);
    overflow-wrap: anywhere;
  }
  @media (max-width: 899px) {
    .source-toolbar :global(.search-field) {
      flex: 1 1 10rem;
      min-width: min(10rem, 100%);
    }
    .source-toolbar :global(.search-field input) {
      width: 100%;
      min-width: 0;
    }
  }
  @media (max-width: 650px) {
    .sources-heading-actions {
      display: grid;
      width: 100%;
      grid-template-columns: 48px minmax(0, 1fr);
    }
    .sources-heading-actions :global([data-slot="button"]) {
      width: 100%;
      white-space: normal;
    }
    .sources-heading-actions :global(button) {
      min-height: 40px;
    }
  }
  @media (max-width: 380px) {
    .sources-heading-actions {
      grid-template-columns: minmax(0, 1fr);
    }
  }
  /* Beside a docked panel the table keeps its rows and drops the audience column; only phones get stacked rows. */
  @container (min-width: 600px) and (max-width: 700px) {
    .accounts-table .shared-column,
    .accounts-table td[data-label="Who can use it"] {
      display: none;
    }
  }
  @container (max-width: 599px) {
    .accounts-table,
    .accounts-table tbody,
    .accounts-table tr,
    .accounts-table td {
      display: block;
    }
    .accounts-table td:empty {
      display: none;
    }
    .accounts-table thead {
      display: none;
    }
    .accounts-table tr {
      display: grid;
      grid-template-columns: minmax(0, 1fr) auto;
      padding: var(--space-3);
      border-bottom: 1px solid var(--color-edge);
    }
    .accounts-table tr:last-child {
      border: 0;
    }
    .accounts-table td {
      padding: var(--space-1);
      border: 0;
      min-width: 0;
    }
    .accounts-table td:first-child {
      grid-column: 1;
    }
    .accounts-table td:nth-child(2),
    .accounts-table td:nth-child(3),
    .accounts-table td:nth-child(4) {
      grid-column: 1;
      padding-left: calc(28px + var(--space-4));
      color: var(--color-ink-muted);
      font-size: var(--text-xs);
    }
    .accounts-table td:nth-child(5) {
      grid-column: 2;
      grid-row: 1;
      align-self: center;
    }
    .accounts-table td:last-child {
      grid-column: 2;
      grid-row: 2 / 5;
      justify-self: end;
    }
  }
  @media (max-width: 599px) {
    .source-toolbar {
      align-items: stretch;
    }
    .source-toolbar :global(.seg.filter-segments) {
      width: 100%;
      flex-wrap: nowrap;
      overflow-x: auto;
    }
  }
  .source-setting-control {
    display: flex;
    min-width: 0;
    align-items: center;
    flex-wrap: wrap;
    gap: var(--space-2);
  }

  .source-setting-control input {
    flex: 1 1 12rem;
    min-width: 0;
  }

  @layer components {
    :global {
      .service-check-actions {
        display: inline-flex;
        align-items: center;
      }

      .service-check-actions > :last-child:not(:only-child) {
        border-inline-start-color: color-mix(in srgb, var(--md-sys-color-on-secondary-container) 22%, transparent);
      }

      .service-check-actions > [data-slot="button"] {
        min-width: var(--control-md);
        min-height: var(--control-md);
      }
    }
  }
</style>

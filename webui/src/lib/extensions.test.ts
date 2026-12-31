import { describe, expect, it } from "vitest";
import {
  addedExtensions,
  extensionAddsSentence,
  extensionCapabilityLabel,
  extensionAttentionRow,
  extensionReviewAction,
  availablePackages,
  compareVersions,
  currentPackages,
  extensionFailureReason,
  goBackChoice,
  goBackKeepsSignIn,
  heldUpdate,
  heldVersionText,
  installedPackage,
  redundantOffers,
  sessionSummary,
  updateDecisions,
  updateNeedsReview,
  valueChanges,
  permissionHost,
  permissionWording,
} from "./extensions";
import { renewalFailureText, sessionReasonText, supporterText, verificationHost } from "./extension-sign-in";
import type { ExtensionPackage, ExtensionStoreItem } from "./api";

const pkg = (overrides: Partial<ExtensionPackage> = {}): ExtensionPackage => ({
  id: "1",
  extensionId: "demo",
  displayName: "Demo",
  version: "1.0.0",
  lifecycle: "active",
  state: "active",
  active: true,
  installed: true,
  permissionReviewRequired: false,
  hasPermissions: true,
  stagedAt: "2026-01-01T00:00:00Z",
  revision: 1,
  ...overrides,
});

describe("extension attention rows", () => {
  const update = { version: "1.4.17" } as ExtensionStoreItem;

  it("describes updates with only the version change", () => {
    expect(extensionAttentionRow(pkg({ version: "1.4.16" }), update)).toEqual({
      subtitle: "Update 1.4.16 → 1.4.17",
      pill: "New version",
      tone: "neutral",
      action: "update",
    });
    expect(extensionAttentionRow(pkg({ version: "1.4.16", permissionReviewRequired: true }), update)).toEqual({
      subtitle: "Update 1.4.16 → 1.4.17 · asks for new access",
      pill: "New access",
      tone: "warn",
      action: "update",
    });
  });

  it("says no new access for a waiting update that asks for nothing more than before", () => {
    expect(
      extensionAttentionRow(
        pkg({ version: "1.4.17", state: "ReviewRequired", permissionReviewRequired: true, asksNothingNew: true }),
        undefined,
        pkg({ version: "1.4.16" }),
      ),
    ).toEqual({
      subtitle: "Update 1.4.16 → 1.4.17 · no new access",
      pill: "New version",
      tone: "neutral",
      action: "review",
    });
  });

  it("describes a downloaded update using its previous version", () => {
    expect(
      extensionAttentionRow(pkg({ version: "1.4.17", state: "ReviewRequired" }), undefined, pkg({ version: "1.4.16" })),
    ).toEqual({
      subtitle: "Update 1.4.16 → 1.4.17 · asks for new access",
      pill: "New access",
      tone: "warn",
      action: "review",
    });
  });

  it.each([
    [{ permissionReviewRequired: true }, "Access needs review", "New access", "warn", "review"],
    [{ state: "ReviewRequired" }, "Access needs review", "New access", "warn", "review"],
    [
      { state: "failed", failureCode: "activation_failed" },
      "Couldn't load: The extension could not be enabled.",
      "Failed",
      "stop",
      "retry",
    ],
    [{ state: "staged" }, "Ready to enable", "Off", "neutral", "enable"],
    [{ state: "disabled", hasPermissions: true }, "Turned off", "Off", "neutral", "enable"],
    [{ state: "disabled", hasPermissions: false }, "Turned off", "Off", "neutral", "enable"],
  ] as const)("maps %j to one fact and one state", (overrides, subtitle, pill, tone, action) => {
    expect(extensionAttentionRow(pkg(overrides))).toEqual({ subtitle, pill, tone, action });
  });

  it("uses safe failure wording for unknown reasons", () => {
    expect(extensionAttentionRow(pkg({ state: "failed", failureCode: "internal_detail" })).subtitle).toBe(
      `Couldn't load: ${extensionFailureReason("internal_detail")}`,
    );
  });
});

it("compares dotted extension versions", () => {
  expect(compareVersions("1.10.0", "1.9.9")).toBeGreaterThan(0);
  expect(compareVersions("2.0", "2.0.0")).toBe(0);
  expect(compareVersions("2.0.0", "2.0.0-beta")).toBeGreaterThan(0);
});

describe("extension catalog", () => {
  it("keeps the newest live package per extension", () => {
    expect(
      currentPackages([
        pkg(),
        pkg({ id: "2", version: "2.0.0", stagedAt: "2026-02-01T00:00:00Z" }),
        pkg({ id: "3", extensionId: "gone", state: "uninstalled" }),
      ]),
    ).toEqual([expect.objectContaining({ id: "2" })]);
  });

  it("offers only new or newer packages", () => {
    const store = [
      { id: "demo", version: "1.0.0" },
      { id: "demo", version: "1.1.0" },
      { id: "new", version: "1.0.0" },
    ] as ExtensionStoreItem[];
    expect(availablePackages(store, [pkg()]).map(item => `${item.id}:${item.version}`)).toEqual([
      "demo:1.1.0",
      "new:1.0.0",
    ]);
  });

  it("excludes historical versions while keeping packages that need action", () => {
    const items = [
      pkg(),
      pkg({ id: "retired", state: "uninstalled", installed: false, stagedAt: "2026-03-01" }),
      pkg({ id: "legacy", extensionId: "legacy-only", state: "rolledback", installed: true }),
      ...["disabled", "staged", "reviewRequired", "failed"].map(state =>
        pkg({ id: state, extensionId: state, state, installed: false }),
      ),
    ];
    expect(currentPackages(items).map(item => item.id)).toEqual([
      "1",
      "disabled",
      "staged",
      "reviewRequired",
      "failed",
    ]);
    expect(
      availablePackages([{ id: "legacy-only", version: "1.0.0" }] as ExtensionStoreItem[], currentPackages(items)),
    ).toHaveLength(1);
  });

  it("does not offer an extension that repeats what Allstarr does, but keeps updating one already installed", () => {
    const store = [
      { id: "spotiflac-jellyfin", displayName: "Jellyfin", version: "1.1.1" },
      { id: "spotiflac-deezer", displayName: "Deezer", version: "1.3.12" },
    ] as ExtensionStoreItem[];
    expect(availablePackages(store, []).map(item => item.id)).toEqual(["spotiflac-deezer"]);
    expect(redundantOffers(store, [])).toEqual([
      { name: "Jellyfin", reason: "Allstarr already uses your Jellyfin server directly." },
    ]);
    const installed = [pkg({ extensionId: "spotiflac-jellyfin", version: "1.0.0" })];
    expect(availablePackages(store, installed).map(item => item.id)).toEqual([
      "spotiflac-jellyfin",
      "spotiflac-deezer",
    ]);
    expect(redundantOffers(store, installed)).toEqual([]);
  });

  it("labels added, unchanged, and removed update access", () => {
    expect(valueChanges(["network", "secret"], ["network", "cache"])).toEqual([
      { value: "network", change: "unchanged" },
      { value: "secret", change: "added" },
      { value: "cache", change: "removed" },
    ]);
  });
});

describe("updating several extensions at once", () => {
  it("never grants what was denied before", () => {
    const permission = (permissionValue: string, decision: string) => ({
      id: permissionValue,
      permissionKind: "network",
      permissionValue,
      required: false,
      decision,
    });
    const before = [permission("api.example.com", "approved"), permission("ads.example.com", "denied")];
    const asked = ["api", "ads", "new"].map(host => permission(`${host}.example.com`, "pending"));

    expect(updateDecisions(asked, before).map(item => [item.value, item.approved])).toEqual([
      ["api.example.com", true],
      ["ads.example.com", false],
      ["new.example.com", true],
    ]);
  });
});

describe("extension sign-in", () => {
  it("shows automatic renewal and safe failure guidance", () => {
    const summary = sessionSummary(
      { state: "signed_in", expiresAt: "2099-06-15T12:00:00Z", renewsAutomatically: true },
      "en-US",
    );
    expect(summary.detail).toContain("Renews automatically.");
    expect(summary.detail).toContain(
      new Date("2099-06-15T12:00:00Z").toLocaleString("en-US", {
        month: "short",
        day: "numeric",
        hour: "numeric",
        minute: "2-digit",
      }),
    );
    expect(summary.detail).not.toContain("2099");
    expect(renewalFailureText("provider_unavailable")).toContain("Your sign-in was kept");
    expect(renewalFailureText("token=private")).not.toContain("private");
    expect(renewalFailureText("renewal_capped", "2026-10-17T16:11:00Z")).toContain("Sign in again before then");
    expect(renewalFailureText("renewal_capped")).toContain("renewed any further");
    expect(renewalFailureText("verification_required")).toContain("Use Sign in");
    expect(renewalFailureText(null)).toBe("");
  });
  it("names every session state in words, not only color", () => {
    expect(sessionSummary({ state: "signed_out" })).toMatchObject({ label: "Not signed in", badge: "suggested" });
    expect(sessionSummary({ state: "verification_pending" })).toMatchObject({ label: "Verification needed" });
    expect(sessionSummary({ state: "expired", expiresAt: "2026-01-01T00:00:00Z" })).toMatchObject({
      label: "Sign in needed",
      badge: "degraded",
    });
    const signedIn = sessionSummary({ state: "signed_in", expiresAt: "2099-06-15T12:00:00Z" }, "en-US");
    expect(signedIn).toMatchObject({ label: "Signed in", badge: "healthy" });
    expect(signedIn.detail).toContain(
      new Date("2099-06-15T12:00:00Z").toLocaleString("en-US", {
        month: "short",
        day: "numeric",
        hour: "numeric",
        minute: "2-digit",
      }),
    );
    expect(signedIn.detail).not.toContain("2099");
  });

  it("explains failures with a recovery step and never echoes unknown codes", () => {
    expect(sessionReasonText(null)).toBe("");
    expect(sessionReasonText("origin_not_approved")).toContain("Review access");
    expect(sessionReasonText("provider_unavailable")).toContain("Try again");
    expect(sessionReasonText("internal_detail_code")).toBe("Sign-in didn't complete. Try again.");
  });

  it("says whether this extension is signed in as a supporter, and until when", () => {
    expect(supporterText({ active: false, ended: false })).toContain("gives supporters more");
    expect(supporterText({ active: true, until: "2027-01-26T12:00:00Z", ended: false }, "en-US")).toBe(
      "Signed in as a supporter until January 26, 2027.",
    );
    expect(supporterText({ active: true, ended: false })).toBe("Signed in as a supporter.");
    expect(supporterText({ active: false, ended: true })).toContain("ended");
  });

  it("shows only the host of safe verification links", () => {
    expect(verificationHost("https://verify.example.test/challenge?id=private")).toBe("verify.example.test");
    expect(verificationHost("javascript:alert(1)")).toBe("");
    expect(verificationHost("http://verify.example.test/")).toBe("");
    expect(verificationHost("not a url")).toBe("");
  });
});

describe("extension permission review", () => {
  it("shows a wildcard host as the person wrote it, not percent-encoded", () => {
    expect(permissionHost("https://*.cdn.example.test/")).toBe("*.cdn.example.test");
    expect(permissionWording("network", "https://*.cdn.example.test/").title).toBe("Connect to *.cdn.example.test");
    expect(permissionHost("https://api.example.test/")).toBe("api.example.test");
    expect(permissionHost("not a url")).toBe("not a url");
  });

  it("names a whole-cache permission in plain words", () => {
    expect(permissionWording("cache", "*").title).toBe("Keep its own cache");
    expect(permissionWording("cache", "tokens").title).toBe("Store “tokens” data in its own cache");
    expect(permissionWording("secret", "arl").title).toBe("Read the saved “arl” setting");
  });
});

describe("extension package failures", () => {
  it("explains known failure codes without exposing implementation details", () => {
    expect(extensionFailureReason("required_permission_denied")).toContain("permission was denied");
    expect(extensionFailureReason("staged_contents_invalid")).toContain("package changed");
    expect(extensionFailureReason("unknown_internal_code")).toContain("Retry the package");
  });
});

describe("extension review actions", () => {
  it.each([
    [{ needsPermissions: true, update: true }, "Approve and update"],
    [{ needsPermissions: true, update: false }, "Approve and turn on"],
    [{ needsPermissions: false, update: true }, "Update"],
    [{ needsPermissions: false, update: false }, "Turn on"],
    [{ needsPermissions: true, update: true, keepOff: true }, "Approve, keep off"],
    [{ needsPermissions: false, update: true, keepOff: true }, "Update"],
    [{ needsPermissions: true, update: true, busy: true }, "Updating…"],
    [{ needsPermissions: true, update: false, busy: true }, "Turning on…"],
    [{ needsPermissions: false, update: true, retry: true }, "Try again"],
    [{ needsPermissions: false, update: true, retry: true, busy: true }, "Updating…"],
  ])("describes the reviewed action for %j", (input, label) => {
    expect(extensionReviewAction(input)).toBe(label);
  });
});

describe("going back to the version before an update", () => {
  const running = pkg({ id: "two", version: "2.0.0", registryId: "one-catalog" });
  const kept = pkg({
    id: "one",
    version: "1.0.0",
    registryId: "one-catalog",
    state: "uninstalled",
    active: false,
    kept: true,
  });
  const store = (version: string) => [{ id: "Demo", displayName: "Demo", version }] as ExtensionStoreItem[];

  it("offers the kept version for the installed one, also while an update waits for its review", () => {
    const waiting = pkg({ id: "three", version: "3.0.0", state: "reviewrequired", active: false });
    const items = [waiting, running, kept];
    expect(goBackChoice(items, waiting)).toEqual({ from: running, to: kept });
    expect(installedPackage(items, waiting)).toBe(running);
    expect(goBackChoice([running, { ...kept, kept: false }], running)).toBeNull();
    expect(goBackChoice([kept], kept)).toBeNull();
    expect(goBackChoice([{ ...running, extensionId: "other" }, kept], running)).toBeNull();
  });

  it("says when the sign-in of another catalog isn't used", () => {
    expect(goBackKeepsSignIn({ from: running, to: kept })).toBe(true);
    const elsewhere = { ...kept, registryId: "other-catalog" };
    expect(goBackKeepsSignIn({ from: running, to: elsewhere })).toBe(true);
    expect(goBackKeepsSignIn({ from: { ...running, usesSignedSession: true }, to: elsewhere })).toBe(false);
  });

  it("holds the version somebody went back from until a newer one appears", () => {
    const back = pkg({ version: "1.0.0", heldVersion: "2.0.0" });
    expect(availablePackages(store("2.0.0"), [back])).toEqual([]);
    expect(availablePackages(store("1.5.0"), [back])).toEqual([]);
    expect(availablePackages(store("2.0.1"), [back])).toHaveLength(1);
    expect(heldUpdate(store("2.0.0"), back)?.version).toBe("2.0.0");
    expect(heldUpdate(store("2.0.1"), back)).toBeUndefined();
    expect(heldUpdate(store("2.0.0"), pkg())).toBeUndefined();
  });

  it("names both versions while the step back waits", () => {
    const back = pkg({ version: "1.0.0", state: "reviewrequired", permissionReviewRequired: true, goingBack: true });
    expect(extensionAttentionRow(back, undefined, running)).toEqual({
      subtitle: "Going back 2.0.0 → 1.0.0",
      pill: "Going back",
      tone: "neutral",
      action: "review",
    });
    expect(extensionReviewAction({ needsPermissions: true, update: true, back: true })).toBe("Approve and go back");
    expect(extensionReviewAction({ needsPermissions: false, update: true, back: true })).toBe("Go back");
  });
});

describe("extensions that update themselves", () => {
  const running = pkg({ updatesItself: true });
  const waiting = pkg({
    id: "2",
    version: "2.0.0",
    state: "reviewrequired",
    active: false,
    installed: false,
    permissionReviewRequired: true,
    previousPackageId: "1",
    stagedAt: "2026-02-01T00:00:00Z",
  });

  it("says when the next version waits for a review", () => {
    expect(updateNeedsReview([waiting, running], waiting)).toBe(running);
    expect(extensionAttentionRow(waiting, undefined, running)).toEqual({
      subtitle: "Update needs your review · 1.0.0 → 2.0.0",
      pill: "New access",
      tone: "warn",
      action: "review",
    });
    expect(updateNeedsReview([waiting, pkg()], waiting)).toBeNull();
    expect(updateNeedsReview([running], running)).toBeNull();
    expect(updateNeedsReview([{ ...waiting, goingBack: true }, running], { ...waiting, goingBack: true })).toBeNull();
    // Turned off, it still says so: the version waits either way.
    const off = pkg({ updatesItself: true, state: "disabled", active: false });
    expect(updateNeedsReview([waiting, off], waiting)).toBe(off);
  });

  it("says why a version is held and what comes next", () => {
    expect(heldVersionText(pkg())).toBe("");
    expect(heldVersionText(pkg({ heldVersion: "2.0.0" }))).toBe(
      "You went back from version 2.0.0, so Allstarr won't offer it again. It will offer the next one.",
    );
    expect(heldVersionText(pkg({ heldVersion: "2.0.0", heldVersionFailed: true, updatesItself: true }))).toBe(
      "Version 2.0.0 didn't work, so Allstarr won't try it again. The extension updates itself to the next one.",
    );
  });
});

describe("what extensions added", () => {
  it("lists those turned on and those waiting for their review, not ones turned off", () => {
    const added = addedExtensions([
      pkg({ id: "d2", extensionId: "deezer", displayName: "Deezer" }),
      pkg({ id: "s1", extensionId: "soundcloud", displayName: "SoundCloud", active: false, state: "reviewrequired" }),
      pkg({ id: "t1", extensionId: "tidal", displayName: "Tidal", active: false, state: "disabled" }),
      // A newer version waiting for review doesn't list Deezer twice.
      pkg({
        id: "d3",
        extensionId: "deezer",
        displayName: "Deezer",
        active: false,
        state: "staged",
        stagedAt: "2026-02-01T00:00:00Z",
      }),
    ]);
    expect(added.on.map(item => item.id)).toEqual(["d2"]);
    expect(added.waiting.map(item => item.id)).toEqual(["s1"]);
  });

  it("says what an extension adds in plain words", () => {
    expect(extensionAddsSentence(["metadata", "streaming", "playlist"])).toBe(
      "Adds search, song details, streaming and playlists.",
    );
    expect(extensionAddsSentence(["lyrics"])).toBe("Adds lyrics.");
    expect(extensionAddsSentence([])).toBe("Adds a source.");
    expect(extensionCapabilityLabel("scrobbling")).toBe("Listening history");
  });
});

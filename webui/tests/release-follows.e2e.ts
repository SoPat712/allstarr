import { expect, test, type Page } from "@playwright/test";
import type { FollowedReleaseArtist, FollowedReleaseLabel, FollowedReleaseLabelStatus, ReleaseFollowRule, ReleaseInbox, ReleaseInboxEntry, ReleaseRulePreview, UpcomingRelease } from "../src/lib/api";
import { appearance, capture } from "./intelligence-fixtures";
import { mockForYou } from "./for-you-fixtures";
import type { ConcertList, ConcertPlaces } from "../src/lib/concerts";

const household: ReleaseFollowRule = { action: "notify", types: ["album", "ep", "single"], includeLive: false, includeRemixes: false, includeCompilations: false };
const artists: FollowedReleaseArtist[] = [
  { providerId: "catalog", artistId: "north", displayName: "North" },
  { providerId: "catalog", artistId: "mira", displayName: "Mira", rule: { ...household, action: "addToLibrary", types: ["album"] }, ruleSince: "2026-10-01T00:00:00Z" },
];
const release = (id: string, overrides: Partial<ReleaseInboxEntry> = {}): ReleaseInboxEntry => ({ id, title: id, artist: "North", releaseDate: "2026-10-23", datePrecision: "day",
  type: "album", isExplicit: false, edition: "", exclusionReason: null, sources: [], artworkUrl: "", ...overrides });
const upcoming = (id: string, overrides: Partial<UpcomingRelease> = {}): UpcomingRelease => ({ id, title: id, artist: "North", releaseDate: "2026-11-06", datePrecision: "day",
  type: "album", source: "musicbrainz", secondaryTypes: [], preAdded: false, ...overrides });

function inbox(): ReleaseInbox {
  return {
    entries: [
      release("open-skies", { title: "Open Skies", editions: [release("open-skies-deluxe", { title: "Open Skies (Deluxe)", edition: "Deluxe edition" }), release("open-skies-clean", { title: "Open Skies (Clean)", edition: "Clean" })] }),
      release("contours", { title: "Contours", artist: "Mira", type: "ep", releaseDate: "2026-10-16" }),
    ],
    excluded: [],
    coverage: artists.map(artist => ({ artist, status: "known", checkedAt: "2026-10-28T08:00:00Z" })),
    upcoming: [
      upcoming("winter-lights", { title: "Winter Lights", releaseDate: "2026-11-06" }),
      upcoming("harbor", { title: "Harbor", artist: "Mira", type: "single", releaseDate: "2026-12", datePrecision: "month", preAdded: true }),
      upcoming("night-swim", { title: "Night Swim", type: "album", secondaryTypes: ["Live"], releaseDate: "2027-02-12" }),
    ],
  };
}

async function mockFollows(page: Page) {
  const state = {
    inbox: inbox(), artists: structuredClone(artists),
    labels: [{ label: { musicBrainzLabelId: "aaaaaaaa-0000-4000-8000-000000000001", name: "Harbor Records", country: "GB" }, status: "known", checkedAt: "2026-10-28T10:00:00Z", releases: 2 }] as FollowedReleaseLabelStatus[],
    calendar: { path: "/allstarr/v1/calendar/first-token.ics", url: "https://music.example.com/allstarr/v1/calendar/first-token.ics" as string | null },
    calls: [] as Array<{ method: string; path: string; body: any }>,
    concerts: { status: "notSetUp", resumesAt: null, source: "ticketmaster", place: null, placeIsPersonal: false, artists: [], followed: 2, pending: 0, notFound: 0 } as ConcertList,
    places: { household: null, personal: null } as ConcertPlaces,
    concertReads: 0,
  };
  await mockForYou(page);
  await page.route("**/api/admin/concerts**", async route => {
    const request = route.request(), path = new URL(request.url()).pathname, method = request.method();
    const body = request.postData() ? request.postDataJSON() : null;
    if (path === "/api/admin/concerts" && method === "GET") {
      state.concertReads++;
      // The first read still has an artist to look up; the next one has them all.
      const pending = state.concertReads === 1 ? state.concerts.pending : 0;
      return route.fulfill({ json: { ...state.concerts, pending } });
    }
    if (path === "/api/admin/concerts/place" && method === "GET") return route.fulfill({ json: state.places });
    if (path === "/api/admin/concerts/place" && method === "PUT") {
      state.calls.push({ method, path, body });
      state.places = { ...state.places, personal: { countryCode: body.countryCode, city: body.city, latitude: null, longitude: null, radiusKm: body.radiusKm } };
      state.concerts = { ...state.concerts, place: state.places.personal, placeIsPersonal: true };
      return route.fulfill({ json: state.places });
    }
    return route.fallback();
  });
  await page.route("**/api/admin/releases**", async route => {
    const request = route.request(), url = new URL(request.url()), path = url.pathname, method = request.method();
    if (!["127.0.0.1", "localhost"].includes(url.hostname)) return route.abort();
    const body = request.postData() ? request.postDataJSON() : null;
    if (method !== "GET" || path.includes("/search") || path.endsWith("/calendar")) state.calls.push({ method, path: path + url.search, body });
    const reply = (json: unknown, status = 200) => route.fulfill({ json, status });
    if (path === "/api/admin/releases" && method === "GET") return reply(state.inbox);
    if (path === "/api/admin/releases/artists" && method === "GET") return reply(state.artists);
    if (path === "/api/admin/releases/rules/default") return reply(household);
    if (path === "/api/admin/releases/artists/rule/preview") {
      const rule: ReleaseFollowRule = body.rule ?? state.artists.find(item => item.artistId === body.artistId)?.rule ?? household;
      const all = [{ title: "Open Skies", type: "album", releaseDate: "2026-10-23" }, { title: "Lantern", type: "single", releaseDate: "2026-08-14" }, { title: "Tidal (Live)", type: "album", releaseDate: "2026-06-02" }];
      const preview: ReleaseRulePreview = { rule, status: "known", added: all.filter(item => !item.title.includes("Live") && rule.types.includes(item.type as never)),
        skipped: [...all.filter(item => !item.title.includes("Live") && !rule.types.includes(item.type as never)).map(item => ({ ...item, reason: "type" })),
          ...(rule.includeLive ? [] : [{ ...all[2], reason: "live" }])] };
      if (rule.includeLive) preview.added.push(all[2]);
      return reply(preview);
    }
    if (path === "/api/admin/releases/artists/rule" && method === "PUT") {
      const index = state.artists.findIndex(item => item.artistId === body.artistId);
      state.artists[index] = { ...state.artists[index], rule: body.rule };
      return reply(state.artists[index]);
    }
    if (path === "/api/admin/releases/labels" && method === "GET") return reply(state.labels);
    if (path === "/api/admin/releases/labels/search") return reply([{ musicBrainzLabelId: "bbbbbbbb-0000-4000-8000-000000000002", name: "Lighthouse Music", country: "US", disambiguation: "indie label" }] satisfies FollowedReleaseLabel[]);
    if (path === "/api/admin/releases/labels" && method === "PUT") { state.labels.push({ label: body, status: "unknown", checkedAt: null, releases: 0 }); return route.fulfill({ status: 204 }); }
    if (path.startsWith("/api/admin/releases/labels/") && method === "DELETE") { state.labels = state.labels.filter(item => !path.endsWith(item.label.musicBrainzLabelId)); return route.fulfill({ status: 204 }); }
    const preAdd = /^\/api\/admin\/releases\/upcoming\/([^/]+)\/pre-add$/.exec(path);
    if (preAdd) {
      const item = state.inbox.upcoming!.find(entry => entry.id === decodeURIComponent(preAdd[1]))!;
      item.preAdded = method === "PUT";
      return reply(item);
    }
    if (path === "/api/admin/releases/calendar") return reply(state.calendar);
    if (path === "/api/admin/releases/calendar/reset") { state.calendar = { path: "/allstarr/v1/calendar/second-token.ics", url: "https://music.example.com/allstarr/v1/calendar/second-token.ics" }; return reply(state.calendar); }
    return route.fallback();
  });
  await page.clock.setFixedTime(new Date("2026-10-28T12:00:00Z"));
  return state;
}

async function openReleases(page: Page) {
  await page.goto("/#/for-you?section=releases");
  await expect(page.getByRole("button", { name: "Following (2)", exact: true })).toBeVisible();
}

for (const width of [360, 768, 1280]) for (const theme of ["light", "dark"] as const) {
  test(`Follows, upcoming releases and rules fit at ${width}px ${theme}`, async ({ page }) => {
    await appearance(page, width, theme);
    await mockFollows(page);
    await openReleases(page);
    const coming = page.getByRole("region", { name: "Coming up", exact: true });
    await expect(coming).toContainText("3 announced releases · 1 to add when out");
    await expect(coming).toContainText("Fri, Nov 6");
    await expect(coming).toContainText("December 2026, day to be announced");
    await expect(coming).toContainText("North · Album · Live");
    await page.getByRole("button", { name: "Labels (1)", exact: true }).waitFor();
    await page.getByText("2 other editions", { exact: true }).click();
    await expect(page.getByRole("button", { name: "Open Deluxe edition of Open Skies", exact: true })).toBeVisible();
    await capture(page, "follows-releases", width, theme);

    await page.getByRole("button", { name: "Following (2)", exact: true }).click();
    const followed = page.getByRole("dialog", { name: "Followed artists (2)", exact: true });
    await expect(followed).toContainText("Household default · Lists new releases");
    await expect(followed).toContainText("Adds new albums to your library");
    await followed.getByRole("button", { name: "Release rule for Mira", exact: true }).click();
    const rule = page.getByRole("dialog", { name: "New releases from Mira", exact: true });
    await expect(rule.getByRole("region", { name: "Preview" })).toContainText("Would be added (1)");
    await expect(rule.getByRole("region", { name: "Preview" })).toContainText("Lantern");
    await capture(page, "follows-rule", width, theme);
    await rule.getByRole("button", { name: "Cancel", exact: true }).click();
    await followed.getByRole("button", { name: "Done", exact: true }).click();

    await page.getByRole("button", { name: "Labels (1)", exact: true }).click();
    const labels = page.getByRole("dialog", { name: "Followed labels (1)", exact: true });
    await expect(labels).toContainText("2 new releases · checked 2 hours ago");
    await labels.getByRole("searchbox", { name: "Find a label to follow" }).fill("Light");
    await expect(labels.getByRole("button", { name: "Follow Lighthouse Music", exact: true })).toBeVisible();
    await capture(page, "follows-labels", width, theme);
  });
}

test("A follow's rule is edited with the keyboard and previewed before it is saved", async ({ page }) => {
  const state = await mockFollows(page);
  await openReleases(page);
  await page.getByRole("button", { name: "Following (2)", exact: true }).click();
  const followed = page.getByRole("dialog", { name: "Followed artists (2)", exact: true });
  await followed.getByRole("button", { name: "Release rule for North", exact: true }).focus();
  await page.keyboard.press("Enter");
  const rule = page.getByRole("dialog", { name: "New releases from North", exact: true });
  const preview = rule.getByRole("region", { name: "Preview" });
  await expect(preview).toContainText("Would be listed (2)");
  await expect(preview.getByRole("listitem").filter({ hasText: "Tidal (Live)" })).toContainText("Album · Jun 2, 2026 · Live recording");
  const save = rule.getByRole("button", { name: "Save rule", exact: true });
  await expect(save).toBeDisabled();

  const useDefault = rule.getByRole("switch", { name: "Use the household default" });
  await useDefault.focus();
  await page.keyboard.press("Space");
  await expect(useDefault).not.toBeChecked();
  await rule.getByRole("tab", { name: "List it" }).focus();
  await page.keyboard.press("ArrowRight");
  await expect(rule.getByRole("tab", { name: "Add to my library" })).toHaveAttribute("aria-selected", "true");
  const singles = rule.getByRole("checkbox", { name: "Singles" });
  await singles.focus();
  await page.keyboard.press("Space");
  await expect(singles).not.toBeChecked();
  await expect(preview).toContainText("Would be added (1)");
  await expect(preview.getByRole("listitem").filter({ hasText: "Lantern" })).toContainText("Single · Aug 14, 2026 · Type not added");
  await rule.getByRole("switch", { name: "Include live recordings" }).check();
  await expect(preview).toContainText("Would be added (2)");
  const previews = state.calls.filter(call => call.path === "/api/admin/releases/artists/rule/preview");
  expect(previews.at(-1)!.body).toEqual({ providerId: "catalog", artistId: "north", libraryArtistId: null,
    rule: { action: "addToLibrary", types: ["album", "ep"], includeLive: true, includeRemixes: false, includeCompilations: false } });

  await save.focus();
  await page.keyboard.press("Enter");
  await expect(rule).toBeHidden();
  await expect(page.getByText("Rule saved for North", { exact: true })).toBeVisible();
  await expect(followed).toContainText("Adds new albums and EPs to your library");
  expect(state.calls.filter(call => call.method === "PUT" && call.path === "/api/admin/releases/artists/rule").map(call => call.body)).toEqual([
    { providerId: "catalog", artistId: "north", libraryArtistId: null, rule: { action: "addToLibrary", types: ["album", "ep"], includeLive: true, includeRemixes: false, includeCompilations: false } },
  ]);

  // Going back to the household default saves no rule of its own.
  await followed.getByRole("button", { name: "Release rule for North", exact: true }).click();
  await rule.getByRole("switch", { name: "Use the household default" }).check();
  await rule.getByRole("button", { name: "Save rule", exact: true }).click();
  await expect(followed).toContainText("Household default · Lists new releases");
  expect(state.calls.filter(call => call.method === "PUT" && call.path === "/api/admin/releases/artists/rule").at(-1)!.body.rule).toBeNull();
});

test("Upcoming releases are asked for and taken back, and editions open their own release", async ({ page }) => {
  const state = await mockFollows(page);
  await openReleases(page);
  const winter = page.getByRole("switch", { name: "Add Winter Lights when it's out" });
  await winter.focus();
  await page.keyboard.press("Space");
  await expect(page.getByText("Winter Lights will be added when it's out", { exact: true })).toBeVisible();
  await expect(winter).toBeChecked();
  await page.getByRole("switch", { name: "Add Harbor when it's out" }).uncheck();
  await expect(page.getByText("Harbor won't be added", { exact: true })).toBeVisible();
  await expect(page.getByRole("region", { name: "Coming up" })).toContainText("3 announced releases · 1 to add when out");
  expect(state.calls.filter(call => call.path.includes("/pre-add")).map(call => `${call.method} ${call.path}`)).toEqual([
    "PUT /api/admin/releases/upcoming/winter-lights/pre-add", "DELETE /api/admin/releases/upcoming/harbor/pre-add",
  ]);

  const fold = page.getByText("2 other editions", { exact: true });
  await fold.focus();
  await page.keyboard.press("Enter");
  await page.getByRole("button", { name: "Open Clean of Open Skies", exact: true }).click();
  await expect(page).toHaveURL(/release=open-skies-clean/);
});

test("Labels are found, followed and unfollowed", async ({ page }) => {
  const state = await mockFollows(page);
  await openReleases(page);
  await page.getByRole("button", { name: "Labels (1)", exact: true }).click();
  const labels = page.getByRole("dialog", { name: "Followed labels (1)", exact: true });
  await labels.getByRole("searchbox", { name: "Find a label to follow" }).fill("Lighthouse");
  await expect(labels).toContainText("US · indie label");
  await labels.getByRole("button", { name: "Follow Lighthouse Music", exact: true }).click();
  const updated = page.getByRole("dialog", { name: "Followed labels (2)", exact: true });
  await expect(updated.getByRole("button", { name: "Following Lighthouse Music", exact: true })).toBeDisabled();
  await expect(updated.getByRole("list", { name: "Labels you follow" })).toContainText("Lighthouse MusicNot checked yet");
  await updated.getByRole("button", { name: "Unfollow Harbor Records", exact: true }).click();
  await expect(page.getByRole("dialog", { name: "Followed labels (1)", exact: true })).toBeVisible();
  expect(state.calls.filter(call => call.method !== "GET").map(call => `${call.method} ${call.path}`)).toEqual([
    "PUT /api/admin/releases/labels", "DELETE /api/admin/releases/labels/aaaaaaaa-0000-4000-8000-000000000001",
  ]);
  expect(state.calls.find(call => call.method === "PUT")!.body).toEqual({ musicBrainzLabelId: "bbbbbbbb-0000-4000-8000-000000000002", name: "Lighthouse Music", country: "US", disambiguation: "indie label" });
});

test("The calendar address is shown only when asked for, copied and replaced", async ({ page, context }) => {
  await context.grantPermissions(["clipboard-read", "clipboard-write"]);
  const state = await mockFollows(page);
  await openReleases(page);
  expect(state.calls.some(call => call.path === "/api/admin/releases/calendar")).toBe(false);
  await page.getByText("Subscribe in your calendar app", { exact: true }).click();
  const address = page.getByRole("textbox", { name: "Calendar address" });
  await expect(address).toHaveValue("https://music.example.com/allstarr/v1/calendar/first-token.ics");
  await page.getByRole("button", { name: "Copy calendar address", exact: true }).click();
  await expect(page.getByText("Calendar address copied.", { exact: true })).toBeVisible();
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe("https://music.example.com/allstarr/v1/calendar/first-token.ics");
  await page.getByRole("button", { name: "Make a new address", exact: true }).click();
  await page.getByRole("alertdialog").getByRole("button", { name: "Make a new address", exact: true }).click();
  await expect(address).toHaveValue("https://music.example.com/allstarr/v1/calendar/second-token.ics");
  expect(state.calls.filter(call => call.path.startsWith("/api/admin/releases/calendar")).map(call => `${call.method} ${call.path}`)).toEqual([
    "GET /api/admin/releases/calendar", "POST /api/admin/releases/calendar/reset",
  ]);
});

test("Without a music address the calendar shows its path and says where the address is set", async ({ page }) => {
  const state = await mockFollows(page);
  state.calendar = { path: "/allstarr/v1/calendar/first-token.ics", url: null };
  await openReleases(page);
  await page.getByText("Subscribe in your calendar app", { exact: true }).click();
  await expect(page.getByRole("textbox", { name: "Calendar address" })).toHaveValue("/allstarr/v1/calendar/first-token.ics");
  await expect(page.getByText(/Put your server's music address in front of this path/)).toBeVisible();
});

const concertList: ConcertList = {
  status: "ready", resumesAt: null, source: "ticketmaster", placeIsPersonal: false, followed: 2, pending: 1, notFound: 0,
  place: { countryCode: "US", city: "Brooklyn", latitude: null, longitude: null, radiusKm: 100 },
  artists: [
    { artist: { id: "art_north", name: "North", imageUrl: null }, url: "https://www.ticketmaster.com/north-tickets/artist/1", otherCount: 14, checkedAt: "2026-10-28T11:00:00Z",
      nearby: [
        { id: "ev1", name: "North: Open Skies Tour", url: "https://www.ticketmaster.com/event/ev1", date: "2027-03-14", time: "20:00", startsAt: "2027-03-15T00:00:00Z", timeZone: "America/New_York", status: "onSale", onSaleAt: null,
          venue: { name: "Kings Theatre", city: "Brooklyn", region: "NY", countryCode: "US" }, distanceKm: 4.2 },
        { id: "ev2", name: "North", url: "https://www.ticketmaster.com/event/ev2", date: "2027-04-02", time: null, startsAt: null, timeZone: null, status: "notYetOnSale", onSaleAt: "2027-01-10T15:00:00Z",
          venue: { name: "Prudential Center", city: "Newark", region: "NJ", countryCode: "US" }, distanceKm: 18.9 }] },
    { artist: { id: "art_harbor", name: "Harbor Lights", imageUrl: null }, url: "https://www.ticketmaster.com/harbor-tickets/artist/2", otherCount: 3, checkedAt: "2026-10-28T11:00:00Z", nearby: [] },
  ],
};

for (const width of [390, 1280]) for (const theme of ["light", "dark"] as const) {
  test(`Concerts near you list followed artists' shows at ${width}px ${theme}`, async ({ page }) => {
    await appearance(page, width, theme);
    const state = await mockFollows(page);
    state.concerts = structuredClone(concertList);
    await openReleases(page);
    const section = page.getByRole("region", { name: "Concerts near you" });
    await expect(section.getByRole("list", { name: "Artists playing near you" })).toContainText("Kings Theatre, Brooklyn, US · 4 km away");
    await expect(section.getByRole("link", { name: /Tickets for North on .*2027.*Ticketmaster/ }).first()).toHaveAttribute("href", "https://www.ticketmaster.com/event/ev1");
    await expect(section).toContainText("Not on sale yet");
    // The first answer still had an artist to look up; the section asks again by itself.
    await expect.poll(() => state.concertReads).toBeGreaterThanOrEqual(2);
    await expect(section.getByText(/Checking .* more artist/)).toHaveCount(0);
    await expect(section).toContainText("Playing elsewhere: 1 artist");
    await capture(page, "concerts", width, theme);
  });
}

test("A listener sets their own concert place", async ({ page }) => {
  const state = await mockFollows(page);
  state.concerts = { ...structuredClone(concertList), pending: 0 };
  await openReleases(page);
  const section = page.getByRole("region", { name: "Concerts near you" });
  await section.getByRole("button", { name: "Change place", exact: true }).click();
  const form = section.getByRole("form", { name: "Your concert place" });
  await form.getByLabel("Country").fill("gb");
  await form.getByLabel("City").fill("Leeds");
  await form.getByLabel("Within (km)").fill("50");
  await form.getByRole("button", { name: "Save my place", exact: true }).click();
  await expect(section).toContainText("Leeds, GB within 50 km (your place)");
  expect(state.calls.find(call => call.path === "/api/admin/concerts/place")?.body).toEqual({ countryCode: "GB", city: "Leeds", radiusKm: 50 });
});

test("Without a Ticketmaster key a listener is told who can turn concerts on", async ({ page }) => {
  await mockFollows(page);
  await openReleases(page);
  const section = page.getByRole("region", { name: "Concerts near you" });
  await expect(section).toContainText("Ask your administrator to add a Ticketmaster key.");
  await expect(section.getByRole("button", { name: "Change place" })).toHaveCount(0);
});

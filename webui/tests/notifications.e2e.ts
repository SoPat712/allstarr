import { expect, test, type Page, type Route } from "@playwright/test";
import { expectContainedMobileGeometry } from "./mobile-geometry";
import { waitForSettledOptions } from "./app-api-mocks";

test.use({ timezoneId: "Europe/Berlin" });

const telegramToken = "123456789:AAexampleFixtureTokenValue_abcdefgh";
const goodNews = [
  ["followed-artist-release", "New release"],
  ["playlist-changed", "Playlist changed"],
  ["weekly-mixes-ready", "Weekly mixes"],
] as const;
const problems = [
  ["provider-login", "A source needs signing in again"],
  ["disk-space", "Disk space is low"],
] as const;
const phone = {
  id: "11111111-1111-4111-8111-111111111111",
  displayName: "My phone",
  kind: "ntfy",
  enabled: true,
  household: false,
  hasDestination: true,
  revision: 2,
  events: {
    "provider-login": true,
    "disk-space": true,
    "followed-artist-release": true,
    "playlist-changed": true,
    "weekly-mixes-ready": true,
  } as Record<string, boolean>,
};
const chat = {
  ...phone,
  id: "22222222-2222-4222-8222-222222222222",
  displayName: "Household chat",
  kind: "gotify",
  household: true,
  events: { ...phone.events, "followed-artist-release": false },
};

async function reply(route: Route, data: unknown, status = 200) {
  return route.fulfill({ status, contentType: "application/json", body: JSON.stringify(data) });
}

async function mockNotifications(page: Page) {
  const state = {
    channels: [{ ...phone }, { ...chat }],
    revision: 4,
    deliveries: [
      {
        id: "d-batch",
        channelId: phone.id,
        event: "listener",
        kind: "playlist-changed",
        severity: "warning",
        status: "failed",
        attempt: 5,
        createdAt: "2026-12-12T18:00:00Z",
        safeError: "The destination rejected the notification.",
        items: 3,
        canResend: true,
      },
      {
        id: "d-held",
        channelId: chat.id,
        event: "listener",
        kind: "weekly-mixes-ready",
        severity: "warning",
        status: "pending",
        attempt: 0,
        createdAt: "2026-12-12T21:30:00Z",
        nextAttemptAt: "2099-12-13T06:00:00Z",
        items: 1,
        canResend: false,
      },
      {
        id: "d-problem",
        channelId: chat.id,
        event: "resolved",
        kind: "disk-space",
        severity: "warning",
        status: "delivered",
        attempt: 1,
        createdAt: "2026-12-11T09:00:00Z",
        items: 0,
        canResend: false,
      },
      {
        id: "d-test",
        channelId: phone.id,
        event: "test",
        kind: "test",
        severity: "warning",
        status: "delivered",
        attempt: 1,
        createdAt: "2026-12-10T09:00:00Z",
        items: 0,
        canResend: false,
      },
    ] as Array<Record<string, unknown>>,
  };
  const writes: Array<{ method: string; path: string; body: Record<string, unknown> | null }> = [];
  const settings = () => ({
    events: [
      ...problems.map(([kind, heading]) => ({
        kind,
        group: "problem",
        heading,
        defaults: { household: true, personal: true },
      })),
      ...goodNews.map(([kind, heading]) => ({
        kind,
        group: "good-news",
        heading,
        defaults: { household: false, personal: true },
      })),
    ],
  });
  const snapshot = () => ({
    channels: state.channels,
    deliveries: state.deliveries,
    revision: state.revision,
    permittedDestinations: [],
    thresholds: {
      warningBytes: 5 * 1024 ** 3,
      warningPercent: 5,
      criticalBytes: 1024 ** 3,
      criticalPercent: 1,
      hysteresisBytes: 1024 ** 3,
      hysteresisPercent: 1,
      cooldownMinutes: 30,
    },
  });
  await page.route("**/api/admin/**", async route => {
    const url = new URL(route.request().url()),
      path = url.pathname,
      method = route.request().method();
    if (path === "/api/admin/auth/me")
      return reply(route, {
        authenticated: true,
        backend: "Jellyfin",
        user: { id: "viewer", name: "Viewer", isAdministrator: true },
      });
    if (path === "/api/admin/auth/oidc/status") return reply(route, { enabled: false });
    if (path === "/api/admin/onboarding/status")
      return reply(route, {
        completed: true,
        setupOpen: false,
        shouldRedirectToSetup: false,
        schemaVersion: "onboarding-v1",
        completedSteps: ["backend-identity"],
        revision: 1,
        recoveryNotices: [],
        migration: { available: false, completed: false, firstRun: false },
      });
    if (path === "/api/admin/ui/schema") return reply(route, { configSections: [] });
    if (path === "/api/admin/updates/stream")
      return route.fulfill({ contentType: "text/event-stream", body: ": fixture\n\n" });
    if (path === "/api/admin/alerts/incidents") return reply(route, []);
    if (path === "/api/admin/alerts") return reply(route, snapshot());
    if (path === "/api/admin/alerts/notifications" && method === "GET") return reply(route, settings());
    const body = route.request().postDataJSON() as Record<string, unknown> | null;
    if (method === "GET") return reply(route, {});
    writes.push({ method, path: path + url.search, body });
    if (path.endsWith("/test")) {
      state.deliveries = [
        {
          id: `d-${state.deliveries.length}`,
          channelId: path.split("/").at(-2),
          event: "test",
          kind: url.searchParams.get("kind") ?? "test",
          status: "queued",
          createdAt: "2026-12-13T10:00:00Z",
          items: 0,
        },
        ...state.deliveries,
      ];
      return reply(route, { deliveryId: "queued", preview: null }, 202);
    }
    if (path.endsWith("/resend")) {
      state.deliveries = state.deliveries.map(item =>
        path.includes(item.id as string)
          ? { ...item, status: "pending", attempt: 0, safeError: null, canResend: false }
          : item,
      );
      return reply(route, snapshot());
    }
    if (path.startsWith("/api/admin/alerts/channels")) {
      const old = state.channels.find(channel => path.endsWith(channel.id));
      if (old && body!.expectedRevision !== old.revision)
        return reply(
          route,
          { error: "Alert settings changed or the action is temporarily unavailable. Reload before retrying." },
          409,
        );
      const channel = {
        ...(old ?? { ...phone, id: "33333333-3333-4333-8333-333333333333", revision: 0, events: { ...phone.events } }),
        displayName: body!.displayName as string,
        kind: body!.kind as string,
        enabled: body!.enabled as boolean,
        household: body!.household as boolean,
      } as typeof phone;
      channel.revision++;
      if (body!.events) channel.events = { ...channel.events, ...(body!.events as Record<string, boolean>) };
      state.channels = [...state.channels.filter(item => item.id !== channel.id), channel];
      return reply(route, channel, old ? 200 : 201);
    }
    return reply(route, {});
  });
  return { state, writes };
}

async function dismissToasts(page: Page) {
  const dismiss = page.getByRole("button", { name: "Dismiss notification", exact: true });
  while (await dismiss.count()) await dismiss.first().click();
}

for (const width of [360, 768, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Notification settings fit at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await mockNotifications(page);
      await page.goto("/#/settings/alerts");
      const deliveries = page.getByRole("region", { name: "Recent deliveries", exact: true });
      await expect(deliveries).toContainText("Playlist changed");
      await expect(deliveries).toContainText("3 pieces of news");
      await expect(deliveries).toContainText("Waits until");
      await expect(deliveries).toContainText("Disk space is low (cleared)");
      await expect(page.getByRole("region", { name: "Household alerts", exact: true })).toContainText(
        "Sends all 2 problems and 2 of 3 good news",
      );
      await expect(page.getByRole("region", { name: "Your alert channels", exact: true })).toContainText(
        "Sends all 2 problems and all 3 good news",
      );
      await expect(page.getByRole("region", { name: "Good news wording", exact: true })).toHaveCount(0);
      await expectContainedMobileGeometry(page);
      await page.screenshot({ path: `test-results/shots-notifications/alerts-${width}-${theme}.png`, fullPage: true });

      await page.getByRole("button", { name: "Events for Household chat", exact: true }).click();
      const panel = page.getByRole("dialog", { name: "Household chat", exact: true });
      await expect(panel.getByRole("checkbox", { name: "New release", exact: true })).not.toBeChecked();
      await expect(panel.getByRole("switch", { name: "Quiet hours", exact: true })).toHaveCount(0);
      await expectContainedMobileGeometry(page);
      await page.screenshot({
        path: `test-results/shots-notifications/messages-${width}-${theme}.png`,
        fullPage: true,
      });
      await page.keyboard.press("Escape");
      await expect(panel).toHaveCount(0);

      await page.getByRole("button", { name: "Add personal channel", exact: true }).click();
      const dialog = page.getByRole("dialog", { name: "Add an alert channel", exact: true });
      await dialog.getByRole("button", { name: "Channel type", exact: true }).click();
      // The list slides open; an option picked while it moves can land on its neighbour.
      await waitForSettledOptions(page.getByRole("listbox"), "Telegram");
      await page.getByRole("option", { name: "Telegram", exact: true }).click();
      await expect(dialog.getByLabel("Bot token", { exact: true })).toBeVisible();
      await expectContainedMobileGeometry(page);
      await page.screenshot({
        path: `test-results/shots-notifications/telegram-${width}-${theme}.png`,
        fullPage: true,
      });
    });
  }

test("Telegram and Gotify channels save their details once and never show them again", async ({ page }) => {
  const { writes } = await mockNotifications(page);
  await page.goto("/#/settings/alerts");
  await page.getByRole("button", { name: "Add personal channel", exact: true }).click();
  let dialog = page.getByRole("dialog");
  await dialog.getByRole("button", { name: "Channel type", exact: true }).click();
  // The list slides open; an option picked while it moves can land on its neighbour.
  await waitForSettledOptions(page.getByRole("listbox"), "Telegram");
  await page.getByRole("option", { name: "Telegram", exact: true }).click();
  await dialog.getByLabel("Channel name", { exact: true }).fill("Family chat");
  const save = dialog.getByRole("button", { name: "Save channel", exact: true });
  await expect(save).toBeDisabled();
  await dialog.getByLabel("Bot token", { exact: true }).fill("not-a-token");
  await expect(dialog.getByRole("alert")).toContainText("bot token");
  await expect(dialog.getByRole("alert")).not.toContainText("not-a-token");
  await dialog.getByLabel("Bot token", { exact: true }).fill(telegramToken);
  await dialog.getByLabel("Chat id", { exact: true }).fill("-1001234567890");
  await expect(save).toBeEnabled();
  await save.click();
  await expect(dialog).toHaveCount(0);
  expect(writes.at(-1)).toMatchObject({
    method: "POST",
    path: "/api/admin/alerts/channels",
    body: {
      displayName: "Family chat",
      kind: "telegram",
      token: telegramToken,
      chatId: "-1001234567890",
      expectedRevision: 0,
    },
  });
  expect(writes.at(-1)!.body).not.toHaveProperty("destination");
  const row = page.locator(".channel-row").filter({ has: page.getByText("Family chat", { exact: true }) });
  await expect(row).toContainText("Telegram · Saved · api.telegram.org");
  expect(await page.locator("body").textContent()).not.toContain(telegramToken);

  await page.getByRole("button", { name: "Edit Family chat", exact: true }).click();
  dialog = page.getByRole("dialog");
  await expect(dialog.getByLabel("Bot token", { exact: true })).toHaveValue("");
  await expect(dialog.getByLabel("Chat id", { exact: true })).toHaveValue("");
  await expect(dialog).toContainText("Saved. Leave the bot token and chat blank to keep them.");
  await dialog.getByLabel("Channel name", { exact: true }).fill("Family group");
  await dialog.getByRole("button", { name: "Save channel", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  expect(writes.at(-1)!.body).toEqual({
    displayName: "Family group",
    kind: "telegram",
    enabled: true,
    household: false,
    expectedRevision: 1,
  });

  await page.getByRole("button", { name: "Edit Household chat", exact: true }).click();
  dialog = page.getByRole("dialog");
  await expect(dialog.getByLabel("Gotify server", { exact: true })).toHaveValue("");
  await dialog.getByRole("button", { name: "Channel type", exact: true }).click();
  // The list slides open; an option picked while it moves can land on its neighbour.
  await waitForSettledOptions(page.getByRole("listbox"), "ntfy");
  await page.getByRole("option", { name: "ntfy", exact: true }).click();
  await expect(dialog).toContainText("enter them again to change the type");
  await expect(dialog.getByRole("button", { name: "Save channel", exact: true })).toBeDisabled();
  await dialog.getByRole("button", { name: "Channel type", exact: true }).click();
  // The list slides open; an option picked while it moves can land on its neighbour.
  await waitForSettledOptions(page.getByRole("listbox"), "Gotify");
  await page.getByRole("option", { name: "Gotify", exact: true }).click();
  await dialog.getByLabel("Gotify server", { exact: true }).fill("https://gotify.example.com");
  await dialog.getByLabel("Application token", { exact: true }).fill("AbCdEf.123");
  await dialog.getByRole("button", { name: "Save channel", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  expect(writes.at(-1)!.body).toMatchObject({
    kind: "gotify",
    destination: "https://gotify.example.com",
    token: "AbCdEf.123",
    household: true,
  });
  await expect(
    page.locator(".channel-row").filter({ has: page.getByText("Household chat", { exact: true }) }),
  ).toContainText("Gotify · Saved · gotify.example.com");
  expect(await page.locator("body").textContent()).not.toContain("AbCdEf.123");
});

test("A list opened inside the channel dialog stays on its field when the page behind scrolls", async ({ page }) => {
  await mockNotifications(page);
  await page.goto("/#/settings/alerts");
  await page.getByRole("button", { name: "Add personal channel", exact: true }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("button", { name: "Channel type", exact: true }).click();
  // The list slides open; an option picked while it moves can land on its neighbour.
  await waitForSettledOptions(page.getByRole("listbox"), "Telegram");
  const telegram = page.getByRole("option", { name: "Telegram", exact: true });
  await expect(telegram).toBeVisible();
  // Scrolling the page under the dialog (a click scrolling an option into view does the same) must not move the list.
  const shift = await telegram.evaluate(option => {
    const page = document.scrollingElement!,
      top = page.scrollTop,
      before = option.getBoundingClientRect().top;
    page.scrollTop = top > 40 ? top - 40 : top + 40;
    return { scrolled: page.scrollTop - top, moved: option.getBoundingClientRect().top - before };
  });
  expect(shift.scrolled, "the page behind the dialog can scroll").not.toBe(0);
  expect(shift.moved).toBe(0);
  await telegram.click();
  await expect(dialog.getByLabel("Bot token", { exact: true })).toBeVisible();
});

test("Event choices save as they change, with undo and keyboard use", async ({ page }) => {
  const { writes } = await mockNotifications(page);
  await page.goto("/#/settings/alerts");
  const opener = page.getByRole("button", { name: "Events for My phone", exact: true });
  await opener.focus();
  await page.keyboard.press("Enter");
  const panel = page.getByRole("dialog", { name: "My phone", exact: true });
  const mixes = panel.getByRole("checkbox", { name: "Weekly mixes", exact: true });
  await expect(mixes).toBeChecked();
  await mixes.focus();
  await page.keyboard.press("Space");
  await expect.poll(() => writes.length).toBe(1);
  expect(writes[0].body).toEqual({
    displayName: "My phone",
    kind: "ntfy",
    enabled: true,
    household: false,
    expectedRevision: 2,
    events: { "weekly-mixes-ready": false },
  });
  await expect(mixes).not.toBeChecked();
  await expect(page.getByRole("region", { name: "Your alert channels", exact: true })).toContainText(
    "2 of 3 good news",
  );
  await page.getByRole("button", { name: "Undo", exact: true }).click();
  await expect.poll(() => writes.length).toBe(2);
  expect(writes[1].body).toMatchObject({ events: { "weekly-mixes-ready": true }, expectedRevision: 3 });
  await expect(mixes).toBeChecked();
  await dismissToasts(page);

  await panel.getByRole("button", { name: "Example message", exact: true }).click();
  await page.getByRole("option", { name: "Playlist changed", exact: true }).click();
  await panel.getByRole("button", { name: "Send example", exact: true }).click();
  await expect
    .poll(() => writes.at(-1)?.path)
    .toBe(`/api/admin/alerts/channels/${phone.id}/test?kind=playlist-changed`);
  await expect(page.getByRole("region", { name: "Recent deliveries", exact: true })).toContainText(
    "Test: Playlist changed",
  );
  await page.keyboard.press("Escape");
  await expect(panel).toHaveCount(0);
  await expect(opener).toBeFocused();
});

test("A failed delivery can be sent again from the deliveries list", async ({ page }) => {
  const { writes } = await mockNotifications(page);
  await page.goto("/#/settings/alerts");
  const deliveries = page.getByRole("region", { name: "Recent deliveries", exact: true });
  await expect(deliveries).toContainText("The destination rejected the notification.");
  await expect(deliveries.getByRole("button", { name: /^Send again/ })).toHaveCount(1);
  await deliveries.getByRole("button", { name: "Send again: Playlist changed to My phone", exact: true }).click();
  await expect.poll(() => writes.at(-1)?.path).toBe("/api/admin/alerts/deliveries/d-batch/resend");
  await expect(deliveries.getByRole("button", { name: /^Send again/ })).toHaveCount(0);
  await expect(deliveries).not.toContainText("The destination rejected the notification.");
});

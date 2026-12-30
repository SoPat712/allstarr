import { expect, test } from "@playwright/test";
import { chooseOption } from "./app-api-mocks";
import { appearance, capture, mockForYou } from "./for-you-fixtures";
for (const width of [390, 1280])
  for (const theme of ["light", "dark"] as const)
    test(`Listening recap at ${width}px ${theme}`, async ({ page }) => {
      await appearance(page, width, theme);
      await mockForYou(page);
      await page.goto("/#/for-you?section=recap");
      await expect(page.getByRole("heading", { name: "Your listening", exact: true })).toBeAttached();
      await expect(page.getByRole("radiogroup", { name: "Stats period", exact: true }).getByRole("radio")).toHaveCount(
        5,
      );
      if (width === 1280)
        expect(
          await page
            .locator(".stats-lists")
            .evaluate(element => getComputedStyle(element).gridTemplateColumns.split(" ").length),
        ).toBe(2);
      await expect(page.locator(".recap-imports")).not.toHaveAttribute("open");
      await page.locator(".recap-imports > summary").click();
      await expect(page.getByLabel("History file")).toHaveAttribute("multiple", "");
      await page.getByRole("radio", { name: "Past years", exact: true }).click();
      await page.getByRole("button", { name: "Year in review", exact: true }).click();
      await chooseOption(page, "2025");
      await expect(page.getByText("2025 in music", { exact: true })).toBeVisible();
      await capture(page, "recap", width, theme);
    });
test("A past year shows the available yearly highlights", async ({ page }) => {
  const state = await mockForYou(page);
  await page.goto("/#/for-you?section=recap");
  await page.getByRole("radio", { name: "Past years", exact: true }).click();
  await page.getByRole("button", { name: "Year in review", exact: true }).click();
  await chooseOption(page, "2025");
  const summary = page.getByRole("region", { name: "Summary" });
  await expect(summary.getByText("North", { exact: true })).toBeVisible();
  await expect(
    page.getByRole("region", { name: "Top songs", exact: true }).getByText("Blue morning", { exact: true }),
  ).toBeVisible();
  await expect(summary.getByText("5 hours", { exact: true })).toBeVisible();
  expect(state.calls.some(call => call.path === "/api/admin/stats")).toBe(true);
});

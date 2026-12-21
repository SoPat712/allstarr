import { expect, test, type Page } from "@playwright/test";
import { mockApi } from "./app-api-mocks";
import { expectContainedMobileGeometry } from "./mobile-geometry";

// The shared table: a line between header cells resizes its column by drag or keys, the widths are remembered, a
// double-click gives the table its own widths back, and a narrow page scrolls the table instead of dropping columns.
async function openAccounts(page: Page) {
  await mockApi(page);
  await page.goto("#/sources/accounts");
  const table = page.locator("table.data-table").first();
  await expect(table.locator("tbody tr").first()).toBeVisible();
  return table;
}

const headerWidth = (page: Page, name: string) =>
  page
    .locator("table.data-table")
    .first()
    .locator("thead th", { hasText: name })
    .first()
    .evaluate(cell => Math.round(cell.getBoundingClientRect().width));

test("A table's column lines resize columns by drag and keys, and the widths are remembered", async ({
  page,
}, testInfo) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  const table = await openAccounts(page);
  const edges = table.getByRole("separator");
  const count = await table.locator("thead th").count();
  // Every column but the last has a line at its right edge, and a header's name stays its own.
  await expect(edges).toHaveCount(count - 1);
  await expect(table.getByRole("columnheader", { name: "Account", exact: true })).toBeVisible();
  const edge = edges.first();
  const name = ((await edge.getAttribute("aria-label")) ?? "").replace(/^Resize | column$/g, "");
  const before = await headerWidth(page, name);

  const box = (await edge.boundingBox())!;
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.mouse.move(box.x + box.width / 2 + 80, box.y + box.height / 2, { steps: 6 });
  await page.mouse.up();
  await expect.poll(() => headerWidth(page, name)).toBeGreaterThanOrEqual(before + 70);
  const dragged = await headerWidth(page, name);
  await edges.nth(1).hover();
  await table.screenshot({ path: testInfo.outputPath("resized-table.png") });

  await edge.focus();
  await page.keyboard.press("ArrowLeft");
  await expect.poll(() => headerWidth(page, name)).toBeLessThan(dragged);
  const keyed = await headerWidth(page, name);

  await page.reload();
  await expect(table.locator("tbody tr").first()).toBeVisible();
  await expect.poll(() => headerWidth(page, name)).toBe(keyed);

  await table.getByRole("separator").first().dblclick();
  await expect.poll(() => headerWidth(page, name)).toBe(before);
});

test("A narrow page keeps a table's columns and scrolls it sideways, and phones keep the stacked table", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  const table = await openAccounts(page);
  const columns = await table.locator("thead th:visible").count();
  await page.setViewportSize({ width: 820, height: 900 });
  await expect(table.locator("thead th:visible")).toHaveCount(columns);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);

  await page.setViewportSize({ width: 390, height: 844 });
  await expect(table.getByRole("separator")).toHaveCount(0);
  await expectContainedMobileGeometry(page);
});

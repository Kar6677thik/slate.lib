import { expect, test, type Page } from "@playwright/test";
import { connect, mockSlate } from "./fixture";

async function newSpreadsheet(page: Page) {
  await page.keyboard.press("Control+Shift+P");
  await page.getByRole("combobox", { name: "Quick search for notes and commands" }).fill("> new spreadsheet");
  await page.getByRole("option", { name: /^New spreadsheet/ }).click();
  const dialog = page.getByRole("dialog");
  await expect(dialog.getByLabel("Kind")).toHaveValue("sheet");
  await dialog.getByLabel("Title").fill("Budget");
  await expect(dialog.getByLabel("Note name")).toHaveValue("Budget");
  await dialog.getByRole("button", { name: "Create", exact: true }).click();
}

test("a new spreadsheet opens as a grid whose formulas compute and save into the note", async ({ page }) => {
  const state = await mockSlate(page);
  await connect(page);
  await newSpreadsheet(page);

  const grid = page.getByRole("grid").first();
  await expect(grid).toBeVisible();
  const cell = (row: number, column: number) => grid.locator(`[data-cell="${row}:${column}"]`);
  await cell(0, 0).click();
  await page.keyboard.type("5");
  await page.keyboard.press("Enter");
  await expect(cell(0, 0)).toHaveText("5");
  // Enter moved down a row.
  await page.keyboard.type("=A1*2+0.5");
  await page.keyboard.press("Enter");
  await expect(cell(1, 0)).toHaveText("10.5");
  await expect(cell(1, 0)).toHaveClass(/number/);

  await expect
    .poll(() => Array.from(state.notes.values()).find((note) => note.path === "Budget.md")?.markdown)
    .toContain("```sheet\n5\n=A1*2+0.5\n```");
  const saved = Array.from(state.notes.values()).find((note) => note.path === "Budget.md")!.markdown;
  expect(saved).toContain("type: sheet");

  // Errors read as Excel's do.
  await cell(1, 1).click();
  await page.keyboard.type("=1/0");
  await page.keyboard.press("Tab");
  await expect(cell(1, 1)).toHaveText("#DIV/0!");
});

test("an edit made while the sheet is saving is kept and saved after it", async ({ page }) => {
  const state = await mockSlate(page);
  await connect(page);
  await newSpreadsheet(page);
  const grid = page.getByRole("grid").first();
  await expect(grid).toBeVisible();
  const cell = (row: number, column: number) => grid.locator(`[data-cell="${row}:${column}"]`);

  // Hold each save for a moment, so the second edit lands while the first is still under way.
  await page.route("**/api/slate/**", async (route) => {
    if (route.request().method() === "PUT") await new Promise((resolve) => setTimeout(resolve, 1500));
    await route.fallback();
  });
  await cell(0, 0).click();
  await page.keyboard.type("5");
  const saving = page.waitForRequest((request) => request.method() === "PUT" && request.url().includes("/api/slate/"));
  await page.keyboard.press("Enter");
  await saving;
  await page.keyboard.type("7");
  await page.keyboard.press("Enter");
  await expect(cell(1, 0)).toHaveText("7");
  await expect(page.getByRole("status").filter({ hasText: "Not saved yet" })).toBeVisible();

  await expect
    .poll(() => Array.from(state.notes.values()).find((note) => note.path === "Budget.md")?.markdown, { timeout: 15_000 })
    .toContain("```sheet\n5\n7\n```");
  await expect(page.getByText("Not saved yet")).toHaveCount(0);
  await expect(cell(1, 0)).toHaveText("7");
});

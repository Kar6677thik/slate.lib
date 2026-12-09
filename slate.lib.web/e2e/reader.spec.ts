import { expect, test } from "@playwright/test";
import { connect, mockSlate, openNote } from "./fixture";

test("the reader opens dark, switches theme, and keeps its reading settings", async ({ page }) => {
  await mockSlate(page);
  await connect(page);
  await expect(page.locator("html")).toHaveClass(/dark/);
  await openNote(page);
  await expect(page.getByText(/Projects · \d+ min read/)).toBeVisible();

  await page.getByRole("button", { name: "Reading settings" }).click();
  await page.getByRole("menuitemradio", { name: "Large", exact: true }).click();
  await page.getByRole("menuitemradio", { name: "Wide", exact: true }).click();
  await page.keyboard.press("Escape");
  const markdown = page.locator(".markdown").first();
  await expect(markdown).toHaveCSS("font-size", "22px");
  const saved = await page.evaluate(() => JSON.parse(localStorage.getItem("slate.preferences") ?? "{}"));
  expect(saved).toMatchObject({ readerSize: 22, width: 860 });

  await page.getByRole("button", { name: "Switch to light theme" }).click();
  await expect(page.locator("html")).not.toHaveClass(/dark/);
  await page.reload();
  await expect(page.locator("html")).not.toHaveClass(/dark/);
  await expect(page.locator(".markdown").first()).toHaveCSS("font-size", "22px");
  await page.getByRole("button", { name: "Switch to dark theme" }).click();
  await expect(page.locator("html")).toHaveClass(/dark/);
});

test("the labelled sidebar takes the rail's place while the library pane is open", async ({ page }) => {
  await mockSlate(page);
  await connect(page);
  const destinations = page.getByRole("navigation", { name: "Workspace destinations" });
  await expect(destinations.getByRole("button", { name: "Inbox" })).toBeVisible();
  await expect(destinations.getByText("Slate", { exact: true })).toBeVisible();
  await expect(destinations.getByRole("button", { name: "Library" })).toHaveAttribute("aria-current", "page");
  await page.getByRole("button", { name: "Toggle library" }).click();
  // Collapsed: the compact icon rail keeps every destination one click away.
  await expect(page.getByRole("navigation", { name: "Workspace destinations" }).getByRole("button", { name: "Inbox" })).toBeVisible();
  await expect(page.getByText("Quick Thought", { exact: true })).toHaveCount(0);
});

test("Ctrl J opens Ask Slate, and J and K do nothing while typing", async ({ page }) => {
  await mockSlate(page);
  await connect(page);
  await openNote(page);
  await page.locator(".markdown").first().click();
  await page.keyboard.press("Control+j");
  await expect(page.getByLabel("Question", { exact: true })).toBeVisible();
  await page.getByLabel("Question", { exact: true }).fill("jk");
  await expect(page.getByLabel("Question", { exact: true })).toHaveValue("jk");
});

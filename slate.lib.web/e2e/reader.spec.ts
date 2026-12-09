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

test("J pressed twice while the folder loads moves two notes, and a tab chosen meanwhile wins", async ({ page }) => {
  const slate = await mockSlate(page);
  for (const [id, title] of [["0000000b-0000-4000-8000-000000000000", "Build log"], ["0000000c-0000-4000-8000-000000000000", "Coding standards"]] as const)
    slate.notes.set(id, { id, title, path: `Projects/${title}.md`, revision: '"r1"', markdown: `---\nid: ${id}\n---\n\n# ${title}\n\nText.\n` });
  let delay = 0;
  await page.route("**/api/slate/v1/library?*", async (route) => {
    await new Promise((resolve) => setTimeout(resolve, delay));
    await route.fallback();
  });
  await connect(page);
  await openNote(page);
  delay = 600;
  await page.locator("body").press("j");
  await page.locator("body").press("j");
  await expect(page.locator(".reader-title h1")).toHaveText("Coding standards");

  // Now choose another tab before K's lookup lands: the shortcut gives way.
  await page.locator("body").press("k");
  await page.getByRole("tab", { name: /Library architecture/ }).first().click();
  await page.waitForTimeout(900);
  await expect(page.locator(".reader-title h1")).toHaveText("Library architecture");
});

test("after J lands, picking the previous tab by hand makes J start from that tab again", async ({ page }) => {
  const slate = await mockSlate(page);
  for (const [id, title] of [["0000000b-0000-4000-8000-000000000000", "Build log"], ["0000000c-0000-4000-8000-000000000000", "Coding standards"]] as const)
    slate.notes.set(id, { id, title, path: `Projects/${title}.md`, revision: '"r1"', markdown: `---
id: ${id}
---

# ${title}

Text.
` });
  await connect(page);
  await openNote(page);
  await page.locator("body").press("j");
  await expect(page.locator(".reader-title h1")).toHaveText("Build log");
  await page.getByRole("tab", { name: /Library architecture/ }).first().click();
  await expect(page.locator(".reader-title h1")).toHaveText("Library architecture");
  await page.locator("body").press("j");
  await expect(page.locator(".reader-title h1")).toHaveText("Build log");
});

import { test } from "@playwright/test";
import { connect, mockSlate, openNote } from "./fixture";
// Temporary: screenshots for the redesign review. Not committed.
const out = process.env.SHOTS_DIR ?? "test-results/shots";
for (const theme of ["dark", "light"] as const) {
  test(`shots ${theme}`, async ({ page }) => {
    await page.addInitScript((t) => localStorage.setItem("theme", t), theme);
    await mockSlate(page);
    await connect(page);
    await page.screenshot({ path: `${out}/${theme}-home.png` });
    await openNote(page);
    await page.waitForTimeout(600);
    await page.screenshot({ path: `${out}/${theme}-note.png` });
    const toggle = page.getByRole("button", { name: "Toggle details" });
    if ((await toggle.getAttribute("aria-expanded")) !== "true") await toggle.click();
    await page.waitForTimeout(400);
    await page.screenshot({ path: `${out}/${theme}-note-rail.png` });
    await page.setViewportSize({ width: 390, height: 844 });
    await page.waitForTimeout(400);
    await page.screenshot({ path: `${out}/${theme}-phone.png` });
  });
}

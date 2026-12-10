import { createServer, type Server } from "node:http";
import { expect, test } from "@playwright/test";
import { connect, mockSlate, openNote } from "./fixture";

const token = "a".repeat(20) + "B-_" + "c".repeat(20);
const picture = "11111111-2222-4333-8444-555555555555";
const folderToken = "f".repeat(21) + "-_" + "G".repeat(20);
const top = "22222222-3333-4444-8555-666666666666";
const deep = "33333333-4444-4555-8666-777777777777";
const png = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGD4DwABBAEAwS2OUAAAAABJRU5ErkJggg==", "base64");
let upstream: Server;
const seen: string[] = [];

// Stands in for the API's share listener, which the web server reads from SLATE_SHARE_UPSTREAM_URL.
test.beforeAll(async () => {
  upstream = createServer((request, response) => {
    seen.push(request.url ?? "");
    if (request.url === `/v1/shared/${token}`) {
      response.writeHead(200, { "Content-Type": "application/json" });
      response.end(JSON.stringify({
        title: "Raft leader election",
        markdown: `# Raft leader election\n\nEvery server starts as a follower. See [[Log replication]] and [the paper](https://raft.github.io/).\n\n![Diagram](../.assets/${picture}.png)\n`,
        expiresAt: "2027-01-08T00:00:00Z",
      }));
    } else if (request.url === `/v1/shared/${folderToken}`) {
      response.writeHead(200, { "Content-Type": "application/json" });
      response.end(JSON.stringify({
        kind: "folder",
        title: "Distributed systems",
        notes: [
          { id: top, title: "Raft overview", folder: "" },
          { id: deep, title: "Log replication", folder: "Deep dives" },
        ],
        expiresAt: null,
      }));
    } else if (request.url === `/v1/shared/${folderToken}/notes/${top}`) {
      response.writeHead(200, { "Content-Type": "application/json" });
      response.end(JSON.stringify({
        kind: "note",
        title: "Raft overview",
        markdown: `# Raft overview\n\nRead [[Log replication]] next, not [[Private plans]].\n\n![Diagram](../.assets/${picture}.png)\n`,
        expiresAt: null,
        links: [{ raw: "[[Log replication]]", target: "Log replication", heading: null, noteId: deep }],
        folder: { title: "Distributed systems" },
      }));
    } else if (request.url === `/v1/shared/${folderToken}/notes/${top}/assets/${picture}`) {
      response.writeHead(200, { "Content-Type": "image/png", "Content-Length": png.length });
      response.end(png);
    } else if (request.url === `/v1/shared/${token}/assets/${picture}`) {
      response.writeHead(200, { "Content-Type": "image/png", "Content-Length": png.length });
      response.end(png);
    } else {
      response.writeHead(404, { "Content-Type": "application/problem+json" });
      response.end("{}");
    }
  });
  await new Promise<void>((resolve) => upstream.listen(3199, "127.0.0.1", resolve));
});
test.afterAll(() => new Promise<void>((resolve) => upstream.close(() => resolve())));

test("the owner makes a link, sees it once, and stops sharing", async ({ page }) => {
  const slate = await mockSlate(page);
  await connect(page);
  await openNote(page);
  await page.getByRole("button", { name: "Share note" }).click();
  const dialog = page.getByRole("dialog", { name: "Share “Library architecture”" });
  await expect(dialog.getByText("Nobody else can open this note.")).toBeVisible();
  await dialog.getByLabel("Link expires").selectOption({ label: "In 7 days" });
  await dialog.getByLabel("Who it's for (optional)").fill("Reading group");
  await dialog.getByRole("button", { name: "Make link" }).click();
  await expect(dialog.getByLabel("Share link")).toHaveValue(`http://127.0.0.1:3100/s/${"T".repeat(43)}`);
  await expect(dialog.getByText("Reading group")).toBeVisible();
  await expect(dialog.getByText(/Not opened yet · expires/)).toBeVisible();
  expect(slate.requests.find((r) => r.method === "POST" && r.path.endsWith("/shares"))?.body).toEqual({ expiresInDays: 7, label: "Reading group" });

  await dialog.getByRole("button", { name: "Stop sharing Reading group" }).click();
  await expect(dialog.getByText("Nobody else can open this note.")).toBeVisible();
  await expect(dialog.getByLabel("Share link")).toHaveCount(0);
});

test("a reader sees only the note, with other notes as plain text and pictures through the link", async ({ page }) => {
  const response = await page.goto(`/s/${token}`);
  expect(response?.status()).toBe(200);
  expect(response?.headers()["x-robots-tag"]).toBe("noindex, nofollow, noarchive");
  await expect(page.getByRole("heading", { name: "Raft leader election", level: 1 })).toBeVisible();
  await expect(page.locator('meta[name="robots"]')).toHaveAttribute("content", /noindex/);
  await expect(page.locator(".shared-note-ref", { hasText: "Log replication" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Log replication" })).toHaveCount(0);
  await expect(page.getByRole("link", { name: "the paper" })).toHaveAttribute("href", "https://raft.github.io/");
  const image = page.getByRole("img", { name: "Diagram" });
  await expect(image).toHaveAttribute("src", `/s/${token}/assets/${picture}`);
  await expect.poll(() => image.evaluate((img: HTMLImageElement) => img.naturalWidth)).toBe(1);
  const file = await page.request.get(`/s/${token}/assets/${picture}`);
  expect(file.headers()["x-robots-tag"]).toBe("noindex, nofollow, noarchive");
  await expect(page.getByText(/works until/)).toBeVisible();
  await expect(page.getByLabel("Server URL")).toHaveCount(0);
  // One visit is one read, even though the title and the page both need the note.
  expect(seen.filter((url) => url === `/v1/shared/${token}`)).toHaveLength(1);
});

test("a closed or malformed link shows the same quiet page", async ({ page }) => {
  for (const path of [`/s/${"z".repeat(43)}`, "/s/short"]) {
    await page.goto(path);
    await expect(page.getByRole("heading", { name: "This link doesn't open anything" })).toBeVisible();
  }
  expect((await page.request.get(`/s/${token}/assets/${"9".repeat(8)}-2222-4333-8444-555555555555`)).status()).toBe(404);
});

test("the owner shares a folder from its menu, then stops it from the Shared list", async ({ page }) => {
  const slate = await mockSlate(page);
  await connect(page);
  await page.getByRole("button", { name: "Actions for Projects" }).first().click();
  await page.getByRole("menuitem", { name: "Share folder…" }).click();
  const dialog = page.getByRole("dialog", { name: "Share “Projects”" });
  await expect(dialog.getByText("Nobody else can open this folder.")).toBeVisible();
  await expect(dialog.getByText(/including notes you add later/)).toBeVisible();
  await dialog.getByLabel("Include subfolders").check();
  await dialog.getByRole("button", { name: "Make link" }).click();
  await expect(dialog.getByLabel("Share link")).toHaveValue(`http://127.0.0.1:3100/s/${"F".repeat(43)}`);
  await expect(dialog.getByText(/With subfolders · Not opened yet/)).toBeVisible();
  expect(slate.requests.find((r) => r.method === "POST" && r.path === "v1/folder-shares")?.body).toEqual({
    folder: "Projects",
    includeSubfolders: true,
    expiresInDays: null,
    label: null,
  });
  await dialog.getByRole("button", { name: "Close" }).click();

  await page.getByRole("button", { name: "Shared", exact: true }).first().click();
  await expect(page.getByRole("heading", { name: "Shared", level: 1 })).toBeVisible();
  await expect(page.getByText("Folder · Projects · with subfolders")).toBeVisible();
  await page.getByRole("button", { name: "Stop sharing Projects" }).click();
  await expect(page.getByText("Nothing is shared")).toBeVisible();
  expect(slate.requests.some((r) => r.method === "DELETE" && /^v1\/shares\/[a-f0-9-]{36}$/.test(r.path))).toBe(true);
});

test("a folder link lists its notes, opens links between them, and keeps the rest private", async ({ page }) => {
  const response = await page.goto(`/s/${folderToken}`);
  expect(response?.status()).toBe(200);
  expect(response?.headers()["x-robots-tag"]).toBe("noindex, nofollow, noarchive");
  await expect(page.getByRole("heading", { name: "Distributed systems", level: 1 })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Deep dives" })).toBeVisible();
  await expect(page.getByRole("link", { name: "Log replication" })).toHaveAttribute("href", `/s/${folderToken}/n/${deep}`);
  await page.getByRole("link", { name: "Raft overview" }).click();

  await expect(page).toHaveURL(new RegExp(`/s/${folderToken}/n/${top}$`));
  await expect(page.getByRole("heading", { name: "Raft overview", level: 1 })).toBeVisible();
  await expect(page.getByRole("link", { name: "Distributed systems" })).toHaveAttribute("href", `/s/${folderToken}`);
  await expect(page.getByRole("link", { name: "Log replication" })).toHaveAttribute("href", `/s/${folderToken}/n/${deep}`);
  await expect(page.locator(".shared-note-ref", { hasText: "Private plans" })).toBeVisible();
  const image = page.getByRole("img", { name: "Diagram" });
  await expect(image).toHaveAttribute("src", `/s/${folderToken}/n/${top}/assets/${picture}`);
  await expect.poll(() => image.evaluate((img: HTMLImageElement) => img.naturalWidth)).toBe(1);

  // A note the folder link doesn't open shows the same quiet page as a closed link.
  await page.goto(`/s/${folderToken}/n/${"4".repeat(8)}-5555-4666-8777-888888888888`);
  await expect(page.getByRole("heading", { name: "This link doesn't open anything" })).toBeVisible();
});

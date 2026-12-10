// @vitest-environment node
import { afterEach, expect, it, vi } from "vitest";
import { isAllowedPath, DELETE, POST } from "@/app/api/slate/[...path]/route";
import { GET as asset } from "@/app/s/[token]/assets/[id]/route";
import { GET as folderAsset } from "@/app/s/[token]/n/[noteId]/assets/[id]/route";
import { readSharedFolderNote, readSharedNote, shareUpstream, sharingAvailable } from "@/lib/server/shared-notes";

const token = "A".repeat(43);
const id = "11111111-2222-4333-8444-555555555555";
afterEach(() => {
  vi.unstubAllGlobals();
  vi.unstubAllEnvs();
});

it("lets owners manage links through the proxy but never forwards the public read routes", () => {
  expect(isAllowedPath(`v1/notes/${id}/shares`)).toBe(true);
  expect(isAllowedPath(`v1/notes/${id}/shares/${id}`)).toBe(true);
  expect(isAllowedPath("v1/shares")).toBe(true);
  expect(isAllowedPath(`v1/shares/${id}`)).toBe(true);
  expect(isAllowedPath("v1/folder-shares")).toBe(true);
  expect(isAllowedPath(`v1/shared/${token}/notes/${id}`)).toBe(false);
  expect(isAllowedPath(`v1/shared/${token}`)).toBe(false);
  expect(isAllowedPath(`v1/notes/${id}/shares/${id}/extra`)).toBe(false);
  expect(typeof DELETE).toBe("function");
});

it("asks nothing of Slate for malformed links, or when sharing is off", async () => {
  const fetch = vi.fn();
  vi.stubGlobal("fetch", fetch);
  expect(await readSharedNote("short")).toEqual({ state: "closed" });
  expect(await readSharedNote(token)).toEqual({ state: "closed" });
  expect((await asset(new Request("https://web.example/"), { params: Promise.resolve({ token: "x", id }) })).status).toBe(404);
  expect((await asset(new Request("https://web.example/"), { params: Promise.resolve({ token, id: "../v1/status" }) })).status).toBe(404);
  expect(fetch).not.toHaveBeenCalled();
  vi.stubEnv("SLATE_SHARE_UPSTREAM_URL", "https://user:pw@api.internal");
  expect(() => shareUpstream()).toThrow();
});

it("streams an embedded file from the share listener as a sandboxed download", async () => {
  vi.stubEnv("SLATE_SHARE_UPSTREAM_URL", "http://slate-api:8081/");
  const fetch = vi.fn(async () => new Response("png", { headers: { "Content-Type": "image/png", "Set-Cookie": "x=1" } }));
  vi.stubGlobal("fetch", fetch);
  const response = await asset(new Request("https://web.example/", { headers: { Range: "bytes=0-1", Cookie: "secret" } }), {
    params: Promise.resolve({ token, id }),
  });
  expect(response.status).toBe(200);
  expect(response.headers.get("content-type")).toBe("image/png");
  expect(response.headers.get("content-security-policy")).toContain("sandbox");
  expect(response.headers.get("set-cookie")).toBeNull();
  const [url, init] = fetch.mock.calls[0] as unknown as [string, RequestInit];
  expect(url).toBe(`http://slate-api:8081/v1/shared/${token}/assets/${id}`);
  expect(new Headers(init.headers).get("range")).toBe("bytes=0-1");
  expect(new Headers(init.headers).get("cookie")).toBeNull();
});

it("tells a closed link from an unreachable Slate", async () => {
  vi.stubEnv("SLATE_SHARE_UPSTREAM_URL", "http://slate-api:8081");
  vi.stubGlobal("fetch", vi.fn(async () => new Response("{}", { status: 404 })));
  expect(await readSharedNote("B".repeat(43))).toEqual({ state: "closed" });
  vi.stubGlobal("fetch", vi.fn(async () => { throw new Error("down"); }));
  expect(await readSharedNote("C".repeat(43))).toEqual({ state: "unavailable" });
  vi.stubGlobal("fetch", vi.fn(async () => Response.json({ title: "T", markdown: "x", expiresAt: null })));
  expect(await readSharedNote("D".repeat(43))).toEqual({ state: "open", note: { title: "T", markdown: "x", expiresAt: null } });
});

it("makes links only when this web server can open them", async () => {
  expect(sharingAvailable()).toBe(false);
  vi.stubEnv("SLATE_SHARE_UPSTREAM_URL", "http://slate-api:8081");
  vi.stubEnv("SLATE_ALLOWED_SERVERS", "https://a.example,https://b.example");
  expect(sharingAvailable()).toBe(false); // two backends, one share reader
  vi.stubEnv("SLATE_UPSTREAM_URL", "http://slate-api:8080");
  expect(sharingAvailable()).toBe(true); // both names reach the same API
  vi.stubEnv("SLATE_UPSTREAM_URL", "");
  vi.stubEnv("SLATE_ALLOWED_SERVERS", "https://a.example");
  expect(sharingAvailable()).toBe(true);

  vi.stubEnv("SLATE_SHARE_UPSTREAM_URL", "");
  const fetch = vi.fn();
  vi.stubGlobal("fetch", fetch);
  const path = `v1/notes/${id}/shares`;
  const response = await POST(
    new Request("https://web.example/api/slate/" + path, {
      method: "POST",
      headers: { "X-Slate-Server": "https://a.example", Authorization: "Bearer test", "Content-Type": "application/json" },
      body: "{}",
    }),
    { params: Promise.resolve({ path: path.split("/") }) },
  );
  expect(response.status).toBe(503);
  expect(fetch).not.toHaveBeenCalled();
});

it("opens a folder link's page and the notes inside it, and nothing else", async () => {
  vi.stubEnv("SLATE_SHARE_UPSTREAM_URL", "http://slate-api:8081");
  const fetch = vi.fn(async (url: string) =>
    url.endsWith(`/notes/${id}`)
      ? Response.json({ title: "Inside", markdown: "x", links: [], folder: { title: "Course" } })
      : Response.json({ kind: "folder", title: "Course", notes: [{ id, title: "Inside", folder: "" }], expiresAt: null }),
  );
  vi.stubGlobal("fetch", fetch);
  expect(await readSharedNote("E".repeat(43))).toEqual({
    state: "folder",
    folder: { kind: "folder", title: "Course", notes: [{ id, title: "Inside", folder: "" }], expiresAt: null },
  });
  const inside = await readSharedFolderNote("F".repeat(43), id.toUpperCase());
  expect(inside.state).toBe("open");
  expect(fetch.mock.calls.at(-1)?.[0]).toBe(`http://slate-api:8081/v1/shared/${"F".repeat(43)}/notes/${id}`);

  fetch.mockClear();
  expect(await readSharedFolderNote("G".repeat(43), "../v1/status")).toEqual({ state: "closed" });
  const bad = await folderAsset(new Request("https://web.example/"), { params: Promise.resolve({ token, noteId: "x", id }) });
  expect(bad.status).toBe(404);
  expect(fetch).not.toHaveBeenCalled();
  await folderAsset(new Request("https://web.example/"), { params: Promise.resolve({ token, noteId: id, id }) });
  expect(fetch.mock.calls[0]?.[0]).toBe(`http://slate-api:8081/v1/shared/${token}/notes/${id}/assets/${id}`);
});

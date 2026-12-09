// @vitest-environment node
import { afterEach, expect, it, vi } from "vitest";
import { isAllowedPath, DELETE } from "@/app/api/slate/[...path]/route";
import { GET as asset } from "@/app/s/[token]/assets/[id]/route";
import { readSharedNote, shareUpstream } from "@/lib/server/shared-notes";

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

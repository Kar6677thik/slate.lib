import { cache } from "react";
import type { SharedNoteView } from "@/lib/api/contracts";
import { approvedServers, trustedUpstream } from "@/lib/server/slate-upstream";

/** Share tokens are 32 random bytes in unpadded base64url. Anything else is closed without asking Slate. */
export const shareToken = /^[A-Za-z0-9_-]{43}$/;
export const assetIdPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The API's share-only listener, reachable from inside the cluster. Unset means sharing is off. */
export function shareUpstream() {
  const value = process.env.SLATE_SHARE_UPSTREAM_URL?.trim();
  if (!value) return null;
  const url = new URL(value);
  if (!["http:", "https:"].includes(url.protocol) || url.username || url.password || url.search || url.hash)
    throw new Error("Invalid SLATE_SHARE_UPSTREAM_URL");
  return url.href.replace(/\/+$/, "");
}

/**
 * Whether links made now would open. The public pages read one share listener, so every server a browser may
 * connect through has to be that same API: a single approved server, or all of them mapped to one internal upstream.
 */
export function sharingAvailable() {
  if (!shareUpstream()) return false;
  return !!trustedUpstream() || approvedServers().length === 1;
}

export async function fetchShared(path: string, init: RequestInit = {}) {
  const upstream = shareUpstream();
  if (!upstream) return null;
  return fetch(`${upstream}/${path}`, {
    ...init,
    cache: "no-store",
    redirect: "manual",
    signal: AbortSignal.timeout(15000),
  });
}

export type SharedNoteResult =
  | { state: "open"; note: SharedNoteView }
  | { state: "closed" }
  | { state: "unavailable" };

/** One read per request: the metadata and the page share it, so a visit counts once. */
export const readSharedNote = cache(async (token: string): Promise<SharedNoteResult> => {
  if (!shareToken.test(token)) return { state: "closed" };
  try {
    const response = await fetchShared(`v1/shared/${token}`);
    if (!response || response.status === 404) return { state: "closed" };
    if (!response.ok) return { state: "unavailable" };
    return { state: "open", note: (await response.json()) as SharedNoteView };
  } catch {
    return { state: "unavailable" };
  }
});

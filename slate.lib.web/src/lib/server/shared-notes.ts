import { cache } from "react";
import type { Metadata } from "next";
import type { SharedFolderView, SharedNoteView } from "@/lib/api/contracts";
import { approvedServers, trustedUpstream } from "@/lib/server/slate-upstream";

/** Every share page: never indexed, and no referrer leaks the link to sites it links to. */
export const sharedMetadata: Metadata = {
  robots: { index: false, follow: false, nocache: true, googleBot: { index: false, follow: false } },
  referrer: "no-referrer",
};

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
  | { state: "folder"; folder: SharedFolderView }
  | { state: "closed" }
  | { state: "unavailable" };

async function read<T>(path: string): Promise<{ state: "closed" } | { state: "unavailable" } | { state: "ok"; value: T }> {
  try {
    const response = await fetchShared(path);
    if (!response || response.status === 404) return { state: "closed" };
    if (!response.ok) return { state: "unavailable" };
    return { state: "ok", value: (await response.json()) as T };
  } catch {
    return { state: "unavailable" };
  }
}

/** One read per request: the metadata and the page share it, so a visit counts once. */
export const readSharedNote = cache(async (token: string): Promise<SharedNoteResult> => {
  if (!shareToken.test(token)) return { state: "closed" };
  const result = await read<SharedNoteView | SharedFolderView>(`v1/shared/${token}`);
  if (result.state !== "ok") return result;
  return result.value.kind === "folder" ? { state: "folder", folder: result.value } : { state: "open", note: result.value };
});

/** A note inside a shared folder. Closed unless the folder link still opens it right now. */
export const readSharedFolderNote = cache(
  async (token: string, noteId: string): Promise<Exclude<SharedNoteResult, { state: "folder" }>> => {
    if (!shareToken.test(token) || !assetIdPattern.test(noteId)) return { state: "closed" };
    const result = await read<SharedNoteView>(`v1/shared/${token}/notes/${noteId.toLowerCase()}`);
    return result.state === "ok" ? { state: "open", note: result.value } : result;
  },
);

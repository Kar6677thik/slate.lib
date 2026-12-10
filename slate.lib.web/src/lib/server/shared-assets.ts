import { fetchShared } from "@/lib/server/shared-notes";

const closed = (status = 404) =>
  new Response(null, { status, headers: { "Cache-Control": "no-store", "X-Robots-Tag": "noindex, nofollow, noarchive" } });

/**
 * Streams an attachment from the API's share listener as a sandboxed file. The caller has already checked the token
 * and ids, and passes the upstream path; only the Range header goes upstream, and only file headers come back.
 */
export async function streamSharedAsset(request: Request, upstreamPath: string | null) {
  if (!upstreamPath) return closed();
  const range = request.headers.get("range");
  let response: Response | null;
  try {
    response = await fetchShared(upstreamPath, { headers: range ? { Range: range } : undefined });
  } catch {
    return closed(502);
  }
  if (!response) return closed();
  if (!response.ok) return closed(response.status === 404 ? 404 : response.status === 429 ? 429 : 502);
  const headers = new Headers({
    "Cache-Control": "no-store",
    "X-Content-Type-Options": "nosniff",
    "X-Robots-Tag": "noindex, nofollow, noarchive",
    // Files open as files, never as pages that could run script on this origin.
    "Content-Security-Policy": "default-src 'none'; img-src 'self'; media-src 'self'; style-src 'unsafe-inline'; sandbox",
  });
  for (const key of ["content-type", "content-length", "content-disposition", "content-range", "accept-ranges", "etag", "last-modified"]) {
    const value = response.headers.get(key);
    if (value) headers.set(key, value);
  }
  return new Response(response.body, { status: response.status, headers });
}

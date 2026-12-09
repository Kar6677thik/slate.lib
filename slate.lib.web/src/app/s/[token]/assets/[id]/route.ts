import { assetIdPattern, fetchShared, shareToken } from "@/lib/server/shared-notes";

export const dynamic = "force-dynamic";

const closed = (status = 404) =>
  new Response(null, { status, headers: { "Cache-Control": "no-store", "X-Robots-Tag": "noindex, nofollow, noarchive" } });

/** An attachment the shared note embeds, streamed from the API's share listener. */
export async function GET(request: Request, { params }: { params: Promise<{ token: string; id: string }> }) {
  const { token, id } = await params;
  if (!shareToken.test(token) || !assetIdPattern.test(id)) return closed();
  const range = request.headers.get("range");
  let response: Response | null;
  try {
    response = await fetchShared(`v1/shared/${token}/assets/${id.toLowerCase()}`, {
      headers: range ? { Range: range } : undefined,
    });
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

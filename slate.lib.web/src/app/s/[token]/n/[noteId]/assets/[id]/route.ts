import { assetIdPattern, shareToken } from "@/lib/server/shared-notes";
import { streamSharedAsset } from "@/lib/server/shared-assets";

export const dynamic = "force-dynamic";

/** An attachment a note in a shared folder embeds. The API checks the note is still in the folder. */
export async function GET(request: Request, { params }: { params: Promise<{ token: string; noteId: string; id: string }> }) {
  const { token, noteId, id } = await params;
  const valid = shareToken.test(token) && assetIdPattern.test(noteId) && assetIdPattern.test(id);
  return streamSharedAsset(
    request,
    valid ? `v1/shared/${token}/notes/${noteId.toLowerCase()}/assets/${id.toLowerCase()}` : null,
  );
}

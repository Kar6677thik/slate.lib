import { assetIdPattern, shareToken } from "@/lib/server/shared-notes";
import { streamSharedAsset } from "@/lib/server/shared-assets";

export const dynamic = "force-dynamic";

/** An attachment the shared note embeds, streamed from the API's share listener. */
export async function GET(request: Request, { params }: { params: Promise<{ token: string; id: string }> }) {
  const { token, id } = await params;
  const valid = shareToken.test(token) && assetIdPattern.test(id);
  return streamSharedAsset(request, valid ? `v1/shared/${token}/assets/${id.toLowerCase()}` : null);
}

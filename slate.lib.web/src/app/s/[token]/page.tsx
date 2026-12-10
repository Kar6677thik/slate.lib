import type { Metadata } from "next";
import { readSharedNote, sharedMetadata as hidden } from "@/lib/server/shared-notes";
import { SharedClosed, SharedFolder, SharedNote } from "@/components/share/shared-note";

export const dynamic = "force-dynamic";

export async function generateMetadata({ params }: { params: Promise<{ token: string }> }): Promise<Metadata> {
  const result = await readSharedNote((await params).token);
  const title = result.state === "open" ? result.note.title : result.state === "folder" ? result.folder.title : "Slate";
  return { ...hidden, title };
}

export default async function SharedPage({ params }: { params: Promise<{ token: string }> }) {
  const { token } = await params;
  const result = await readSharedNote(token);
  if (result.state === "folder") return <SharedFolder token={token} folder={result.folder} />;
  if (result.state !== "open") return <SharedClosed state={result.state} />;
  return <SharedNote token={token} note={result.note} />;
}

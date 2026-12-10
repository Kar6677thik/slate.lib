import type { Metadata } from "next";
import { readSharedFolderNote, sharedMetadata as hidden } from "@/lib/server/shared-notes";
import { SharedClosed, SharedNote } from "@/components/share/shared-note";

export const dynamic = "force-dynamic";

type Params = { params: Promise<{ token: string; noteId: string }> };

export async function generateMetadata({ params }: Params): Promise<Metadata> {
  const { token, noteId } = await params;
  const result = await readSharedFolderNote(token, noteId);
  return { ...hidden, title: result.state === "open" ? result.note.title : "Slate" };
}

/** A note inside a shared folder. */
export default async function SharedFolderNotePage({ params }: Params) {
  const { token, noteId } = await params;
  const result = await readSharedFolderNote(token, noteId);
  if (result.state !== "open") return <SharedClosed state={result.state} />;
  return <SharedNote token={token} note={result.note} noteId={noteId.toLowerCase()} />;
}

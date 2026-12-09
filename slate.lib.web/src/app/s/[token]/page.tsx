import type { Metadata } from "next";
import { readSharedNote } from "@/lib/server/shared-notes";
import { SharedNote } from "@/components/share/shared-note";

export const dynamic = "force-dynamic";

const hidden: Metadata = {
  robots: { index: false, follow: false, nocache: true, googleBot: { index: false, follow: false } },
  referrer: "no-referrer",
};

export async function generateMetadata({ params }: { params: Promise<{ token: string }> }): Promise<Metadata> {
  const result = await readSharedNote((await params).token);
  return { ...hidden, title: result.state === "open" ? result.note.title : "Slate" };
}

export default async function SharedNotePage({ params }: { params: Promise<{ token: string }> }) {
  const { token } = await params;
  const result = await readSharedNote(token);
  if (result.state !== "open")
    return (
      <main className="shared-page shared-closed">
        <h1>{result.state === "closed" ? "This link doesn't open anything" : "This note can't be shown right now"}</h1>
        <p>
          {result.state === "closed"
            ? "It may have been turned off or have expired. Ask the person who sent it for a new one."
            : "Slate couldn't be reached. Try again in a little while."}
        </p>
      </main>
    );
  return <SharedNote token={token} note={result.note} />;
}

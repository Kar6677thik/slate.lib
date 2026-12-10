"use client";
import { useState } from "react";
import { ArrowLeft, Check, Copy, FileText } from "lucide-react";
import type { SharedFolderView, SharedNoteView } from "@/lib/api/contracts";
import Markdown from "@/components/reader/markdown";
import { ReadingSettings, ThemeToggle } from "@/components/reader/reading-settings";
import { Button } from "@/components/ui/button";

const linkBase = (token: string) => `/s/${encodeURIComponent(token)}`;

function until(expiresAt?: string | null) {
  return expiresAt
    ? `This link works until ${new Date(expiresAt).toLocaleDateString(undefined, { day: "numeric", month: "long", year: "numeric" })}.`
    : "";
}

function SharedHeader({ kind, children }: { kind: string; children?: React.ReactNode }) {
  return (
    <header className="shared-header">
      <div className="shared-brand">
        <strong>Slate</strong>
        <span>{kind}</span>
      </div>
      <div className="shared-tools">
        <ReadingSettings />
        <ThemeToggle />
        {children}
      </div>
    </header>
  );
}

/** The page for a link that opens nothing, or a Slate that can't be reached. Both look the same for every link. */
export function SharedClosed({ state }: { state: "closed" | "unavailable" }) {
  return (
    <main className="shared-page shared-closed">
      <h1>{state === "closed" ? "This link doesn't open anything" : "This note can't be shown right now"}</h1>
      <p>
        {state === "closed"
          ? "It may have been turned off or have expired. Ask the person who sent it for a new one."
          : "Slate couldn't be reached. Try again in a little while."}
      </p>
    </main>
  );
}

/**
 * The public, read-only page a share link opens. It knows nothing about the owner's library or session. Inside a
 * shared folder (`noteId` set), links to the folder's other notes open, and a back link returns to the folder.
 */
export function SharedNote({ token, note, noteId }: { token: string; note: SharedNoteView; noteId?: string }) {
  const [copied, setCopied] = useState(false);
  const words = note.markdown.split(/\s+/).filter(Boolean).length;
  const minutes = Math.max(1, Math.round(words / 230));
  const base = linkBase(token);
  const inFolder = !!noteId && !!note.folder;
  return (
    <div className="shared-page">
      <SharedHeader kind={inFolder ? "shared folder" : "shared note"}>
        <Button
          variant="outline"
          size="sm"
          onClick={() =>
            void navigator.clipboard
              .writeText(note.markdown)
              .then(() => {
                setCopied(true);
                setTimeout(() => setCopied(false), 1500);
              })
              .catch(() => setCopied(false))
          }
        >
          {copied ? <Check size={14} /> : <Copy size={14} />}
          {copied ? "Copied" : "Copy as Markdown"}
        </Button>
      </SharedHeader>
      <main className="shared-body">
        {inFolder && (
          <a className="shared-back" href={base}>
            <ArrowLeft size={14} />
            {note.folder!.title}
          </a>
        )}
        <div className="reader-title">
          <h1>{note.title}</h1>
          <p className="reader-meta">{minutes} min read</p>
        </div>
        <Markdown
          source={note.markdown}
          title={note.title}
          shared={
            inFolder
              ? { base: `${base}/n/${noteId}`, notes: note.links, href: (id) => `${base}/n/${id}` }
              : { base }
          }
        />
      </main>
      <footer className="shared-footer">
        <span>Read-only copy from a private Slate library. {until(note.expiresAt)}</span>
      </footer>
    </div>
  );
}

/** A shared folder's page: its notes, grouped by the subfolder each sits in. */
export function SharedFolder({ token, folder }: { token: string; folder: SharedFolderView }) {
  const base = linkBase(token);
  const groups = new Map<string, SharedFolderView["notes"]>();
  for (const note of folder.notes) {
    const group = groups.get(note.folder);
    if (group) group.push(note);
    else groups.set(note.folder, [note]);
  }
  const ordered = [...groups.entries()].sort(([a], [b]) => (a === "" ? -1 : b === "" ? 1 : a.localeCompare(b)));
  return (
    <div className="shared-page">
      <SharedHeader kind="shared folder" />
      <main className="shared-body">
        <div className="reader-title">
          <h1>{folder.title}</h1>
          <p className="reader-meta">
            {folder.notes.length} note{folder.notes.length === 1 ? "" : "s"}
          </p>
        </div>
        {folder.notes.length === 0 ? (
          <p className="muted">This folder has no notes yet.</p>
        ) : (
          ordered.map(([subfolder, notes]) => (
            <section key={subfolder} className="shared-folder-group" aria-label={subfolder || folder.title}>
              {subfolder && <h2>{subfolder}</h2>}
              <ul>
                {notes
                  .slice()
                  .sort((a, b) => a.title.localeCompare(b.title))
                  .map((note) => (
                    <li key={note.id}>
                      <a href={`${base}/n/${note.id}`}>
                        <FileText size={15} aria-hidden />
                        {note.title}
                      </a>
                    </li>
                  ))}
              </ul>
            </section>
          ))
        )}
      </main>
      <footer className="shared-footer">
        <span>Read-only copy from a private Slate library. {until(folder.expiresAt)}</span>
      </footer>
    </div>
  );
}

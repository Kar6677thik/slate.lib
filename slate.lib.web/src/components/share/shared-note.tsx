"use client";
import { useState } from "react";
import { Check, Copy } from "lucide-react";
import type { SharedNoteView } from "@/lib/api/contracts";
import Markdown from "@/components/reader/markdown";
import { ReadingSettings, ThemeToggle } from "@/components/reader/reading-settings";
import { Button } from "@/components/ui/button";

/** The public, read-only page a share link opens. It knows nothing about the owner's library or session. */
export function SharedNote({ token, note }: { token: string; note: SharedNoteView }) {
  const [copied, setCopied] = useState(false);
  const words = note.markdown.split(/\s+/).filter(Boolean).length;
  const minutes = Math.max(1, Math.round(words / 230));
  const until = note.expiresAt
    ? `This link works until ${new Date(note.expiresAt).toLocaleDateString(undefined, { day: "numeric", month: "long", year: "numeric" })}.`
    : "";
  return (
    <div className="shared-page">
      <header className="shared-header">
        <div className="shared-brand">
          <strong>Slate</strong>
          <span>shared note</span>
        </div>
        <div className="shared-tools">
          <ReadingSettings />
          <ThemeToggle />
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
        </div>
      </header>
      <main className="shared-body">
        <div className="reader-title">
          <h1>{note.title}</h1>
          <p className="reader-meta">{minutes} min read</p>
        </div>
        <Markdown source={note.markdown} title={note.title} shared={token} />
      </main>
      <footer className="shared-footer">
        <span>Read-only copy from a private Slate library. {until}</span>
      </footer>
    </div>
  );
}

"use client";
import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Check, Copy, Link2 } from "lucide-react";
import type { CreatedNoteShare, Note, NoteShare } from "@/lib/api/contracts";
import { useApi } from "@/lib/auth/context";
import { ApiError } from "@/lib/api/client";
import { Button } from "@/components/ui/button";
import { ErrorMessage, Loading, Modal } from "@/components/common/primitives";

export const shareExpiries = [
  { days: null, label: "Never" },
  { days: 30, label: "In 30 days" },
  { days: 7, label: "In 7 days" },
  { days: 1, label: "In 24 hours" },
] as const;

const when = (value: string) =>
  new Date(value).toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric" });

export function shareSummary(share: NoteShare) {
  const opened =
    share.opens === 0
      ? "Not opened yet"
      : `Opened ${share.opens} time${share.opens === 1 ? "" : "s"}${share.lastOpenedAt ? ` · last ${when(share.lastOpenedAt)}` : ""}`;
  return `${opened} · ${share.expiresAt ? `expires ${when(share.expiresAt)}` : "no expiry"}`;
}

export function ShareDialog({ note, onClose }: { note: Pick<Note, "id" | "title">; onClose: () => void }) {
  const api = useApi();
  const client = useQueryClient();
  const key = ["note-shares", note.id];
  const [days, setDays] = useState<number | null>(null);
  const [label, setLabel] = useState("");
  const [created, setCreated] = useState<CreatedNoteShare | null>(null);
  const [copied, setCopied] = useState(false);
  const shares = useQuery({ queryKey: key, queryFn: ({ signal }) => api.shares(note.id, signal) });
  const refresh = () => {
    void client.invalidateQueries({ queryKey: key });
    void client.invalidateQueries({ queryKey: ["all-shares"] });
  };
  const create = useMutation({
    mutationFn: () => api.createShare(note.id, { expiresInDays: days, label: label.trim() || null }),
    onSuccess: (result) => {
      setCreated(result);
      setCopied(false);
      setLabel("");
      refresh();
    },
  });
  const revoke = useMutation({
    mutationFn: (share: NoteShare) => api.revokeShare(note.id, share.id),
    onSuccess: (_, share) => {
      if (created?.share.id === share.id) setCreated(null);
      refresh();
    },
  });
  const address = created ? new URL(created.url, window.location.origin).href : "";
  const copy = () =>
    void navigator.clipboard
      .writeText(address)
      .then(() => {
        setCopied(true);
        setTimeout(() => setCopied(false), 1500);
      })
      .catch(() => setCopied(false));

  return (
    <Modal
      open
      // The link is shown only once; closing mid-request would make a link nobody can copy.
      dismissible={!create.isPending}
      onClose={() => {
        if (!create.isPending) onClose();
      }}
      title={`Share “${note.title}”`}
      description="People with the link get a read-only page. They can't see the rest of your library."
    >
      <div className="share-dialog">
        {created && (
          <section className="share-created" aria-label="New link">
            <div className="share-address">
              <input readOnly value={address} aria-label="Share link" onFocus={(e) => e.currentTarget.select()} />
              <Button onClick={copy}>
                {copied ? <Check size={15} /> : <Copy size={15} />}
                {copied ? "Copied" : "Copy link"}
              </Button>
            </div>
            <p className="muted">Copy it now: Slate keeps only a fingerprint of the link and can&apos;t show it again.</p>
          </section>
        )}
        <form
          className="share-form"
          onSubmit={(event) => {
            event.preventDefault();
            create.mutate();
          }}
        >
          <label>
            <span>Link expires</span>
            <select value={days ?? ""} onChange={(e) => setDays(e.target.value ? Number(e.target.value) : null)}>
              {shareExpiries.map((option) => (
                <option key={option.label} value={option.days ?? ""}>
                  {option.label}
                </option>
              ))}
            </select>
          </label>
          <label>
            <span>Who it&apos;s for (optional)</span>
            <input value={label} maxLength={80} onChange={(e) => setLabel(e.target.value)} placeholder="Reading group" />
          </label>
          <Button type="submit" variant={created ? "outline" : "default"} disabled={create.isPending}>
            <Link2 size={15} />
            {create.isPending ? "Making link…" : created ? "Make another link" : "Make link"}
          </Button>
        </form>
        {create.error && (
          <ErrorMessage
            error={
              create.error instanceof ApiError && create.error.status === 503
                ? new Error("Sharing isn't set up on this web server, so links can't be made here.")
                : create.error
            }
          />
        )}
        <section className="share-list" aria-label="Active links">
          <h3>Active links</h3>
          {shares.isPending ? (
            <Loading label="Loading links…" />
          ) : shares.error ? (
            <ErrorMessage error={shares.error} retry={() => shares.refetch()} />
          ) : shares.data.length === 0 ? (
            <p className="muted">Nobody else can open this note.</p>
          ) : (
            <ul>
              {shares.data.map((share) => (
                <li key={share.id}>
                  <div>
                    <strong>{share.label || "Untitled link"}</strong>
                    <small>{shareSummary(share)}</small>
                  </div>
                  <Button
                    variant="outline"
                    size="sm"
                    aria-label={`Stop sharing ${share.label || "untitled link"}`}
                    disabled={revoke.isPending}
                    onClick={() => revoke.mutate(share)}
                  >
                    Stop sharing
                  </Button>
                </li>
              ))}
            </ul>
          )}
          {revoke.error && <ErrorMessage error={revoke.error} />}
        </section>
      </div>
    </Modal>
  );
}

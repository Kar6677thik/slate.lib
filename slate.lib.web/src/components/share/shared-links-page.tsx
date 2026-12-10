"use client";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { FileText, Folder } from "lucide-react";
import type { NoteShare, NoteShareListing } from "@/lib/api/contracts";
import { ApiError } from "@/lib/api/client";
import { useApi } from "@/lib/auth/context";
import { useWorkspace } from "@/features/notes/workspace-context";
import { Button } from "@/components/ui/button";
import { Empty, ErrorMessage, Loading } from "@/components/common/primitives";
import { shareSummary } from "./share-dialog";

/** Every link that still works, to notes and folders, in one place, with a way to stop each. */
export function SharedLinksPage() {
  const api = useApi();
  const w = useWorkspace();
  const client = useQueryClient();
  const shares = useQuery({ queryKey: ["all-shares"], queryFn: ({ signal }) => api.allShares(signal) });
  const revoke = useMutation({
    mutationFn: async (share: NoteShare) => {
      try {
        await api.revokeAnyShare(share.id);
      } catch (e) {
        // Already stopped (in another tab, say, or its folder moved): the link is closed either way, so just refresh the list.
        if (!(e instanceof ApiError && e.status === 404)) throw e;
      }
    },
    onSuccess: () => {
      for (const key of ["all-shares", "note-shares", "folder-shares"]) void client.invalidateQueries({ queryKey: [key] });
    },
  });
  const name = (listing: NoteShareListing) => `${listing.title}${listing.share.label ? ` (${listing.share.label})` : ""}`;
  return (
    <>
      <div className="view-header">
        <h1>Shared</h1>
        <p>
          Links that let other people read a note or a folder. Slate can&apos;t show a link again after it&apos;s made:
          if one is lost, stop it and make a new one.
        </p>
      </div>
      <div className="scroll-area view-body">
        {shares.isPending ? (
          <Loading label="Loading links…" />
        ) : shares.error ? (
          <ErrorMessage error={shares.error} retry={() => shares.refetch()} />
        ) : shares.data.length === 0 ? (
          <Empty
            title="Nothing is shared"
            detail="Share a note from its toolbar, or a folder from its menu in the library."
          />
        ) : (
          <ul className="shared-links" aria-label="Active links">
            {shares.data.map((listing) => {
              const { share } = listing;
              const folder = !!share.folder;
              return (
                <li key={share.id} className="shared-link-row">
                  {folder ? <Folder size={18} aria-hidden /> : <FileText size={18} aria-hidden />}
                  <div>
                    {folder || !share.noteId ? (
                      <strong>{listing.title}</strong>
                    ) : (
                      <button type="button" className="shared-link-open" onClick={() => w.open(share.noteId!)}>
                        {listing.title}
                      </button>
                    )}
                    <span className="result-path">
                      {folder ? `Folder · ${listing.path}${share.includeSubfolders ? " · with subfolders" : ""}` : listing.path}
                    </span>
                    <small>
                      {share.label ? `For ${share.label} · ` : ""}
                      {shareSummary(share)}
                    </small>
                  </div>
                  <Button
                    variant="outline"
                    size="sm"
                    aria-label={`Stop sharing ${name(listing)}`}
                    disabled={revoke.isPending}
                    onClick={() => revoke.mutate(share)}
                  >
                    Stop sharing
                  </Button>
                </li>
              );
            })}
          </ul>
        )}
        {revoke.error && <ErrorMessage error={revoke.error} />}
      </div>
    </>
  );
}

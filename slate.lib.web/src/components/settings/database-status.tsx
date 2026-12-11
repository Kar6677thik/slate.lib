"use client";
import { useQuery } from "@tanstack/react-query";
import type { DatabaseStatus } from "@/lib/api/contracts";
import { useApi } from "@/lib/auth/context";

/** One line on the library database and whether its copy of the library still matches the notes. */
export function describeDatabase(status: DatabaseStatus): { tone: "ok" | "warn" | "muted"; text: string } {
  if (status.state === "NotConfigured") return { tone: "muted", text: "Not set up on this server." };
  if (status.state === "Incompatible") return { tone: "warn", text: "Its schema is newer than this server. Notes are unaffected." };
  const store = status.store;
  if (store?.serving === "database") {
    if (store.detail) return { tone: "warn", text: `Your notes are served from the database. ${store.detail}` };
    const failed = (store.notes?.failed ?? 0) + (store.comments?.failed ?? 0);
    if (failed > 0)
      return { tone: "warn", text: `Your notes are served from the database; ${failed} file${failed === 1 ? "" : "s"} couldn't be brought up to date yet.` };
    if (!store.checkedAt) return { tone: "muted", text: "Your notes are served from the database; the files haven't been checked against it yet." };
    const extra = (store.notes?.extra.length ?? 0) + (store.comments?.extra.length ?? 0);
    if (extra > 0)
      return {
        tone: "warn",
        text: `Your notes are served from the database. The files hold ${extra} thing${extra === 1 ? "" : "s"} it doesn't (left as they are).`,
      };
    return { tone: "ok", text: "Your notes are served from the database, and the files match it." };
  }
  if (store?.detail) return { tone: "warn", text: store.detail };
  if (status.state !== "Ready") return { tone: "muted", text: "Connecting… Notes are unaffected." };
  const mirror = status.mirror;
  const check = mirror?.comparison;
  const notes = check ? `${check.items.toLocaleString()} note${check.items === 1 ? "" : "s"}` : "";
  switch (mirror?.state) {
    case "InSync":
      return { tone: "ok", text: `Copy matches your notes (${notes}, ${check?.folders.toLocaleString()} folders).` };
    case "Different": {
      const count = (check?.missing ?? 0) + (check?.extra ?? 0) + (check?.different ?? 0);
      return { tone: "warn", text: `Copy differs from your notes in ${count} place${count === 1 ? "" : "s"}. Your notes are unaffected.` };
    }
    case "Failed":
      return { tone: "warn", text: "Copying failed; it will retry. Your notes are unaffected." };
    case "Syncing":
    case "Waiting":
      return { tone: "muted", text: "Copying your notes…" };
    default:
      return { tone: "muted", text: "Ready. Not copying notes." };
  }
}

export function DatabaseStatusPanel() {
  const api = useApi();
  const query = useQuery({ queryKey: ["database"], queryFn: ({ signal }) => api.database(signal), refetchInterval: 30_000 });
  // A failed refresh shows even when an older answer is cached, so a stale "matches" never stands in for a live one.
  const line = query.error
    ? { tone: "warn" as const, text: "Couldn't reach the server for the latest status." }
    : query.data
      ? describeDatabase(query.data)
      : { tone: "muted" as const, text: "Checking…" };
  const checked = query.error ? undefined : (query.data?.store?.checkedAt ?? query.data?.mirror?.comparison?.checkedAt);
  return (
    <div className="database-status" data-tone={line.tone}>
      <span>Library database</span>
      <p className="fine-print" role="status">
        {line.text}
        {checked && (
          <>
            {" "}
            Checked <time dateTime={checked}>{new Date(checked).toLocaleString()}</time>.
          </>
        )}
      </p>
    </div>
  );
}

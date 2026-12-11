import { describe, expect, it } from "vitest";
import { describeDatabase } from "@/components/settings/database-status";

const ready = { state: "Ready", schemaVersion: 1, latestSchemaVersion: 1 };
const comparison = { checkedAt: "2026-12-11T00:00:00Z", items: 412, folders: 30, missing: 0, extra: 0, different: 0 };

describe("describeDatabase", () => {
  it("says when the copy matches, with how much it holds", () => {
    expect(describeDatabase({ ...ready, mirror: { state: "InSync", comparison } })).toEqual({
      tone: "ok",
      text: "Copy matches your notes (412 notes, 30 folders).",
    });
  });
  it("counts the places a copy differs, and says notes are unaffected", () => {
    const line = describeDatabase({ ...ready, mirror: { state: "Different", comparison: { ...comparison, missing: 1, different: 2 } } });
    expect(line.tone).toBe("warn");
    expect(line.text).toBe("Copy differs from your notes in 3 places. Your notes are unaffected.");
  });
  it("says when the database serves, and whether the files caught up", () => {
    const check = { checked: 10, rewritten: 0, failed: 0, extra: [] };
    const checkedAt = "2026-12-11T00:00:00Z";
    expect(describeDatabase({ ...ready, store: { serving: "database", notes: check, comments: check, checkedAt } })).toEqual({
      tone: "ok",
      text: "Your notes are served from the database, and the files match it.",
    });
    expect(describeDatabase({ ...ready, store: { serving: "database", notes: { ...check, failed: 2 }, comments: check, checkedAt } }).text).toBe(
      "Your notes are served from the database; 2 files couldn't be brought up to date yet.",
    );
    expect(describeDatabase({ ...ready, store: { serving: "database", notes: { ...check, extra: ["Loose.md"] }, comments: check, checkedAt } })).toEqual({
      tone: "warn",
      text: "Your notes are served from the database. The files hold 1 thing it doesn't (left as they are).",
    });
    expect(describeDatabase({ ...ready, store: { serving: "database" } }).tone).toBe("muted");
  });
  it("shows why a switch was refused", () => {
    const line = describeDatabase({ ...ready, store: { serving: "files", detail: "The first switch to the database was refused." } });
    expect(line).toEqual({ tone: "warn", text: "The first switch to the database was refused." });
  });
  it("is quiet when the server has no database", () => {
    expect(describeDatabase({ ...ready, state: "NotConfigured" })).toEqual({ tone: "muted", text: "Not set up on this server." });
  });
});

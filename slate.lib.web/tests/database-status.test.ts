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
  it("is quiet when the server has no database", () => {
    expect(describeDatabase({ ...ready, state: "NotConfigured" })).toEqual({ tone: "muted", text: "Not set up on this server." });
  });
});

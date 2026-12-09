import { describe, expect, it } from "vitest";
import type { Entry, FolderPage } from "@/lib/api/contracts";
import { folderEntries, folderOf, siblingNote } from "@/features/notes/sibling-notes";

const note = (path: string, id: string | null = path): Entry => ({ name: path.split("/").at(-1)!, path, isDirectory: false, id, title: null });
const folder = (path: string): Entry => ({ name: path.split("/").at(-1)!, path, isDirectory: true, id: null, title: null });

describe("sibling notes for J and K", () => {
  const entries = [folder("Consensus/Archive"), note("Consensus/Paxos.md"), note("Consensus/diagram.png", null), note("Consensus/Raft.md"), note("Consensus/Zab.md")];

  it("finds the folder of a path, with the root as the empty string", () => {
    expect(folderOf("Consensus/Raft.md")).toBe("Consensus");
    expect(folderOf("a/b/c.md")).toBe("a/b");
    expect(folderOf("Top.md")).toBe("");
  });

  it("steps to the next and previous note, skipping folders and files that are not notes", () => {
    expect(siblingNote(entries, "Consensus/Paxos.md", 1)?.path).toBe("Consensus/Raft.md");
    expect(siblingNote(entries, "Consensus/Raft.md", -1)?.path).toBe("Consensus/Paxos.md");
  });

  it("stops at either end and when the note is not listed", () => {
    expect(siblingNote(entries, "Consensus/Paxos.md", -1)).toBeNull();
    expect(siblingNote(entries, "Consensus/Zab.md", 1)).toBeNull();
    expect(siblingNote(entries, "Elsewhere/Note.md", 1)).toBeNull();
  });

  it("reads every page of a folder, and stops at the page limit", async () => {
    const pages: FolderPage[] = [
      { path: "x", entries: [note("x/1.md")], nextPage: 1 },
      { path: "x", entries: [note("x/2.md")], nextPage: 2 },
      { path: "x", entries: [note("x/3.md")], nextPage: null },
    ];
    const asked: number[] = [];
    const list = async (_path: string, page: number) => (asked.push(page), pages[page]);
    expect((await folderEntries(list, "x")).map((e) => e.path)).toEqual(["x/1.md", "x/2.md", "x/3.md"]);
    expect(asked).toEqual([0, 1, 2]);
    expect(await folderEntries(list, "x", 2)).toHaveLength(2);
  });
});

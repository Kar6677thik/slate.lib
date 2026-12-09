import type { Entry, FolderPage } from "@/lib/api/contracts";

/** The folder a note path lives in ("" for the library root). */
export function folderOf(path: string) {
  const slash = path.lastIndexOf("/");
  return slash < 0 ? "" : path.slice(0, slash);
}

/**
 * The note before or after `path` among the notes of its folder, in the folder's listed order, or null at either end.
 * Folders are skipped, as are entries without an id (files the library does not treat as notes).
 */
export function siblingNote(entries: Entry[], path: string, step: 1 | -1): Entry | null {
  const notes = entries.filter((entry) => !entry.isDirectory && entry.id);
  const index = notes.findIndex((entry) => entry.path === path);
  if (index < 0) return null;
  return notes[index + step] ?? null;
}

/** Every entry of a folder, reading as many pages as it has (bounded, so a huge folder cannot stall the shortcut). */
export async function folderEntries(list: (path: string, page: number) => Promise<FolderPage>, path: string, maxPages = 20) {
  const entries: Entry[] = [];
  for (let page = 0; page < maxPages; ) {
    const result = await list(path, page);
    entries.push(...result.entries);
    if (result.nextPage == null) break;
    page = result.nextPage;
  }
  return entries;
}

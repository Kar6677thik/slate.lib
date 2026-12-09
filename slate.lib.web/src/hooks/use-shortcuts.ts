"use client";
import { useEffect, useRef } from "react";
import { useWorkspace } from "@/features/notes/workspace-context";
import { useCommandRegistry } from "@/features/commands/use-command-registry";
import { useApi } from "@/lib/auth/context";
import { usePreferences } from "@/lib/storage/preferences";
import { openAskSlate } from "@/components/ask/ask-slate";
import { folderEntries, folderOf, siblingNote } from "@/features/notes/sibling-notes";

/** True while the keyboard belongs to a field, an editor or an open dialog, where single letters must type. */
function typingTarget(target: EventTarget | null) {
  const element = target as HTMLElement | null;
  if (!element?.closest) return false;
  return !!element.closest("input, textarea, select, [contenteditable=''], [contenteditable='true'], .cm-editor, [role='dialog'], [role='menu'], [role='listbox']");
}
export function useShortcuts() {
  const w = useWorkspace();
  const { executeById } = useCommandRegistry();
  const api = useApi();
  const { prefs } = usePreferences();
  // J/K presses run one after another and each starts where the previous one landed. Refs, not effect state,
  // so a save or other workspace update in the meantime does not drop a pending press.
  const latest = useRef(w);
  latest.current = w;
  const queue = useRef<Promise<void>>(Promise.resolve());
  const landed = useRef<{ from: string; id: string; path: string; shown: boolean } | null>(null);
  // Once the workspace has shown the note a press opened, the hop has done its job: from then on the
  // workspace's own active tab is the truth, so choosing the previous tab by hand is not mistaken for a lag.
  if (landed.current && w.active === landed.current.id) landed.current.shown = true;
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  useEffect(() => {
    /** The note being read, counting one this shortcut opened that the workspace has not rendered or loaded yet. */
    const position = () => {
      const { active, tabs } = latest.current;
      if (!active) return null;
      const hop = landed.current;
      // The workspace has not caught up with the note a press opened yet.
      if (hop && !hop.shown && active === hop.from) return { id: hop.id, path: hop.path };
      // The workspace's own path wins as soon as it has one (it follows renames and moves).
      const tab = tabs.find((t) => t.id === active);
      if (tab?.path) return { id: active, path: tab.path };
      // The opened note is showing but still loading its path.
      return hop && active === hop.id ? { id: hop.id, path: hop.path } : null;
    };
    const step = (direction: 1 | -1) => {
      queue.current = queue.current.then(async () => {
        const start = position();
        if (!start) return;
        try {
          const entries = await folderEntries((path, page) => api.list(path, page), folderOf(start.path));
          const next = siblingNote(entries, start.path, direction);
          // The reader chose another tab, or left, while the folder loaded: that choice wins.
          if (!next?.id || !mounted.current || position()?.id !== start.id) return;
          landed.current = { from: start.id, id: next.id, path: next.path, shown: false };
          latest.current.open(next.id);
        } catch {
          // Reading the folder failed: the shortcut does nothing rather than interrupt reading with an error.
        }
      });
    };
    const onKey = (e: KeyboardEvent) => {
      // J and K walk the notes of the open note's folder, like turning pages, whenever no field has the keyboard.
      if (!e.ctrlKey && !e.metaKey && !e.altKey && !e.shiftKey && w.active && !typingTarget(e.target)) {
        const key = e.key.toLowerCase();
        if (key === "j" || key === "k") {
          e.preventDefault();
          void step(key === "j" ? 1 : -1);
          return;
        }
      }
      if (!(e.ctrlKey || e.metaKey)) return;
      const editing = (e.target as HTMLElement)?.closest(".cm-editor");
      if (e.shiftKey && e.key.toLowerCase() === "p") {
        e.preventDefault();
        w.openCommandCenter(">");
        return;
      }
      if (e.key.toLowerCase() === "k" && !editing) {
        e.preventDefault();
        w.openCommandCenter();
        return;
      }
      if (e.key === "Tab" && w.tabs.length) {
        e.preventDefault();
        void executeById(e.shiftKey ? "workspace.previous-tab" : "workspace.next-tab");
        return;
      }
      if (e.key.toLowerCase() === "w" && w.active) {
        e.preventDefault();
        void executeById("workspace.close-tab");
        return;
      }
      if (e.key.toLowerCase() === "j" && !e.shiftKey && prefs.aiEnabled) {
        e.preventDefault();
        openAskSlate({ scope: w.active ? "note" : "library" });
        return;
      }
      if (e.key.toLowerCase() === "s") {
        e.preventDefault();
        void executeById("document.save");
        return;
      }
      if (e.key.toLowerCase() === "n") {
        e.preventDefault();
        void executeById("create.note");
        return;
      }
      if (e.shiftKey && e.key.toLowerCase() === "c") {
        e.preventDefault();
        void executeById("create.capture");
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [api, executeById, prefs.aiEnabled, w]);
}

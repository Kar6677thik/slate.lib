"use client";
import { useEffect } from "react";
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
  useEffect(() => {
    // Each press takes a ticket; switching tabs or leaving re-renders this effect and voids every ticket.
    let live = true;
    let latest = 0;
    const step = async (direction: 1 | -1) => {
      const tab = w.tabs.find((t) => t.id === w.active);
      if (!tab) return;
      const ticket = ++latest;
      try {
        const entries = await folderEntries((path, page) => api.list(path, page), folderOf(tab.path));
        const next = siblingNote(entries, tab.path, direction);
        if (next?.id && live && ticket === latest) w.open(next.id);
      } catch {
        // Reading the folder failed: the shortcut does nothing rather than interrupt reading with an error.
      }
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
    return () => {
      live = false;
      window.removeEventListener("keydown", onKey);
    };
  }, [api, executeById, prefs.aiEnabled, w]);
}

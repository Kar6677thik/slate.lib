"use client";
import { useEffect, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { ArrowDownToLine, ArrowRightToLine, Download } from "lucide-react";
import { IconButton } from "@/components/common/primitives";
import { downloadBlob } from "@/lib/markdown/assets";
import { Sheet, address, columnName, display, MAX_COLUMNS, MAX_ROWS, type SheetValue } from "@/lib/sheet/sheet";

type Props = {
  csv: string;
  /** The first row names the columns (a table). */
  header: boolean;
  /**
   * Saves the sheet's new CSV; without it the grid is read-only. False when the note can't take it yet: the grid then
   * keeps showing the edit, marked as not saved, and offers it again each time it renders.
   */
  onChange?: (csv: string) => boolean;
  title?: string;
};

type At = { row: number; column: number };

const tone = (value: SheetValue) =>
  value.kind === "number" ? "number" : value.kind === "error" ? "error" : value.kind === "boolean" ? "boolean" : "";

/**
 * A ```sheet block, shown as a grid with each formula's value. When it can be edited, a cell is picked with a click or
 * the arrow keys, and Enter, F2 or typing edits it in the formula bar; Enter or Tab saves, Escape cancels.
 */
export default function SheetGrid({ csv, header, onChange, title }: Props) {
  // An edit the note couldn't take yet; shown in place of the saved sheet until it's taken.
  const [unsaved, setUnsaved] = useState<string | null>(null);
  const shown = unsaved ?? csv;
  const sheet = useMemo(() => {
    try {
      return Sheet.parse(shown);
    } catch {
      return null;
    }
  }, [shown]);
  // Evaluation is bounded, but a sheet that still can't be worked out is reported rather than taking the page down.
  const values = useMemo(() => {
    try {
      return sheet?.evaluate() ?? [];
    } catch {
      return null;
    }
  }, [sheet]);
  useEffect(() => {
    if (unsaved !== null && onChange?.(unsaved)) setUnsaved(null);
  }, [unsaved, onChange]);
  const save = (next: string) => setUnsaved(onChange?.(next) ? null : next);
  const [selected, setSelected] = useState<At | null>(null);
  const [draft, setDraft] = useState<string | null>(null);
  const [extra, setExtra] = useState({ rows: 0, columns: 0 });
  const grid = useRef<HTMLTableElement>(null);
  const editor = useRef<HTMLInputElement>(null);
  const editable = !!onChange && !!sheet;

  // Room to grow while editing: one empty row and column past the content, and at least a few of each.
  const rows = Math.min(MAX_ROWS, Math.max(sheet?.rowCount ?? 0, editable ? 3 : 0) + (editable ? 1 + extra.rows : 0));
  const columns = Math.min(MAX_COLUMNS, Math.max(sheet?.columnCount ?? 0, editable ? 3 : 0) + (editable ? 1 + extra.columns : 0));

  useEffect(() => {
    if (draft !== null) editor.current?.focus();
  }, [draft]);

  if (sheet && !values)
    return (
      <div className="sheet-block sheet-invalid" role="note">
        This sheet&apos;s formulas couldn&apos;t be worked out.
      </div>
    );
  if (!sheet || !values)
    return (
      <div className="sheet-block sheet-invalid" role="note">
        This sheet is too large to show ({MAX_ROWS.toLocaleString()} rows and {MAX_COLUMNS} columns at most).
      </div>
    );

  const input = (at: At | null) => (at ? sheet.input(at.row, at.column) : "");
  const value = (at: At): SheetValue => values[at.row]?.[at.column] ?? { kind: "empty" };

  function focusCell(at: At) {
    setSelected(at);
    requestAnimationFrame(() =>
      grid.current?.querySelector<HTMLElement>(`[data-cell="${at.row}:${at.column}"]`)?.focus(),
    );
  }

  function commit(next: At | null) {
    if (!selected || draft === null || !onChange) return;
    if (draft !== input(selected)) {
      const copy = sheet!.clone();
      copy.set(selected.row, selected.column, draft);
      save(copy.toCsv());
    }
    setDraft(null);
    if (next) focusCell(next);
  }

  function move(at: At, rowStep: number, columnStep: number): At {
    return {
      row: Math.max(0, Math.min(rows - 1, at.row + rowStep)),
      column: Math.max(0, Math.min(columns - 1, at.column + columnStep)),
    };
  }

  function onCellKey(event: KeyboardEvent<HTMLTableCellElement>, at: At) {
    const steps: Record<string, [number, number]> = { ArrowUp: [-1, 0], ArrowDown: [1, 0], ArrowLeft: [0, -1], ArrowRight: [0, 1] };
    if (steps[event.key]) {
      event.preventDefault();
      focusCell(move(at, ...steps[event.key]));
    } else if (editable && (event.key === "Enter" || event.key === "F2")) {
      event.preventDefault();
      setSelected(at);
      setDraft(input(at));
    } else if (editable && (event.key === "Delete" || event.key === "Backspace")) {
      event.preventDefault();
      if (input(at) !== "") {
        const copy = sheet!.clone();
        copy.set(at.row, at.column, "");
        save(copy.toCsv());
      }
    } else if (editable && event.key.length === 1 && !event.ctrlKey && !event.metaKey && !event.altKey) {
      event.preventDefault();
      setSelected(at);
      setDraft(event.key);
    }
  }

  function onEditorKey(event: KeyboardEvent<HTMLInputElement>) {
    if (!selected) return;
    if (event.key === "Enter") {
      event.preventDefault();
      commit(move(selected, event.shiftKey ? -1 : 1, 0));
    } else if (event.key === "Tab") {
      event.preventDefault();
      commit(move(selected, 0, event.shiftKey ? -1 : 1));
    } else if (event.key === "Escape") {
      event.preventDefault();
      setDraft(null);
      focusCell(selected);
    }
  }

  const headerRow = header && rows > 0;
  const bodyStart = headerRow ? 1 : 0;
  const cell = (row: number, column: number) => {
    const at = { row, column };
    const shown = value(at);
    const isSelected = selected?.row === row && selected.column === column;
    const Tag = headerRow && row === 0 ? "th" : "td";
    return (
      <Tag
        key={column}
        data-cell={`${row}:${column}`}
        className={`sheet-cell ${tone(shown)} ${isSelected ? "selected" : ""}`}
        tabIndex={isSelected || (!selected && row === 0 && column === 0) ? 0 : -1}
        aria-selected={isSelected}
        title={input(at).startsWith("=") ? input(at) : undefined}
        onClick={() => setSelected(at)}
        onDoubleClick={() => {
          if (!editable) return;
          setSelected(at);
          setDraft(input(at));
        }}
        onKeyDown={(event) => onCellKey(event, at)}
      >
        {display(shown)}
      </Tag>
    );
  };

  return (
    <div className="sheet-block">
      <div className="sheet-bar">
        <span className="sheet-address">{selected ? address(selected.row, selected.column) : header ? "Table" : "Sheet"}</span>
        {unsaved !== null && (
          <span className="sheet-unsaved" role="status">
            Not saved yet
          </span>
        )}
        {draft !== null ? (
          <input
            ref={editor}
            className="sheet-formula"
            aria-label={`Edit ${selected ? address(selected.row, selected.column) : "cell"}`}
            value={draft}
            onChange={(event) => setDraft(event.target.value)}
            onKeyDown={onEditorKey}
            onBlur={() => commit(null)}
          />
        ) : (
          <span className="sheet-formula muted" aria-live="polite">
            {selected ? input(selected) || (editable ? "Type to fill this cell" : "") : editable ? "Pick a cell to edit it" : ""}
          </span>
        )}
        <div className="inline-actions">
          {editable && (
            <>
              <IconButton label="Add row" onClick={() => setExtra((e) => ({ ...e, rows: e.rows + 1 }))}>
                <ArrowDownToLine size={14} />
              </IconButton>
              <IconButton label="Add column" onClick={() => setExtra((e) => ({ ...e, columns: e.columns + 1 }))}>
                <ArrowRightToLine size={14} />
              </IconButton>
            </>
          )}
          <IconButton
            label="Download as CSV"
            onClick={() => downloadBlob(new Blob([sheet.toCsv() + "\n"], { type: "text/csv" }), `${title?.trim() || "sheet"}.csv`)}
          >
            <Download size={14} />
          </IconButton>
        </div>
      </div>
      <div className="sheet-scroll">
        <table ref={grid} className="sheet-grid" role="grid" aria-label={title ? `${title} sheet` : "Sheet"}>
          <thead>
            <tr>
              <th className="sheet-corner" aria-hidden />
              {Array.from({ length: columns }, (_, c) => (
                <th key={c} scope="col" className="sheet-column">
                  {columnName(c)}
                </th>
              ))}
            </tr>
            {headerRow && (
              <tr className="sheet-header-row">
                <th scope="row" className="sheet-row">
                  1
                </th>
                {Array.from({ length: columns }, (_, c) => cell(0, c))}
              </tr>
            )}
          </thead>
          <tbody>
            {Array.from({ length: Math.max(0, rows - bodyStart) }, (_, i) => {
              const row = i + bodyStart;
              return (
                <tr key={row}>
                  <th scope="row" className="sheet-row">
                    {row + 1}
                  </th>
                  {Array.from({ length: columns }, (_, c) => cell(row, c))}
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
    </div>
  );
}

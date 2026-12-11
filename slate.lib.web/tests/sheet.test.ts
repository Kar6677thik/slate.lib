import { describe, expect, it } from "vitest";
import { readFileSync } from "node:fs";
import path from "node:path";
import { Sheet, display, parseAddress, address, renderBlock, sheetInfo, MAX_ROWS } from "@/lib/sheet/sheet";

type Case = { name: string; cells: Record<string, string>; expect: Record<string, unknown> };
// The same cases Slate.Lib.Core's engine is checked against (tests/Slate.Lib.Tests/SheetTests.cs).
const cases: Case[] = JSON.parse(readFileSync(path.resolve(import.meta.dirname, "../../tests/fixtures/sheet-cases.json"), "utf8"));

describe("sheet formulas", () => {
  it.each(cases.map((c) => [c.name, c] as const))("%s", (_, c) => {
    const sheet = new Sheet();
    for (const [where, input] of Object.entries(c.cells)) {
      const at = parseAddress(where)!;
      sheet.set(at.row, at.column, input);
    }
    const values = sheet.evaluate();
    for (const [where, want] of Object.entries(c.expect)) {
      const at = parseAddress(where)!;
      const got = values[at.row]?.[at.column] ?? { kind: "empty" };
      const label = `${c.name} ${where} = ${display(got)}`;
      if (want === null) expect(got.kind, label).toBe("empty");
      else if (typeof want === "number") expect(got, label).toEqual({ kind: "number", number: want });
      else if (typeof want === "string") expect(got, label).toEqual({ kind: "text", text: want });
      else if (typeof want === "boolean") expect(got, label).toEqual({ kind: "boolean", boolean: want });
      else expect(got, label).toEqual({ kind: "error", text: (want as { error: string }).error });
    }
  });

  it("keeps every cell through CSV", () => {
    const sheet = new Sheet();
    sheet.set(0, 0, "Item");
    sheet.set(0, 1, "Note, with comma");
    sheet.set(1, 0, 'He said "hi"');
    sheet.set(1, 1, "two\nlines");
    sheet.set(2, 2, " padded ");
    sheet.set(3, 0, "=SUM(A1,B1)");
    const csv = sheet.toCsv();
    expect(csv).toBe('Item,"Note, with comma"\n"He said ""hi""","two\nlines"\n,," padded "\n"=SUM(A1,B1)"');
    expect(Sheet.parse(csv).rows).toEqual(Sheet.parse(csv).rows);
    expect(Sheet.parse(csv).toCsv()).toBe(csv);
    expect(Sheet.parse("").rowCount).toBe(0);
    expect(Sheet.parse("a,b\r\n\r\n").toCsv()).toBe("a,b");
  });

  it("names cells", () => {
    expect(parseAddress("AA10")).toEqual({ row: 9, column: 26 });
    expect(address(999, 99)).toBe("CV1000");
    expect(parseAddress("A0")).toBeNull();
  });

  it("renders blocks with a fence that still closes", () => {
    expect(renderBlock("a,b", true)).toBe("```sheet header\na,b\n```");
    expect(renderBlock('"x\n```"', false).startsWith("````sheet\n")).toBe(true);
    expect(sheetInfo("sheet header")).toEqual({ header: true });
    expect(sheetInfo("sheets")).toBeNull();
  });

  it("bounds how deep one formula goes, the same way Sheets.cs does", () => {
    const value = (formula: string) => {
      const sheet = new Sheet();
      sheet.set(0, 0, formula);
      return display(sheet.evaluate()[0][0]);
    };
    expect(value("=" + "(".repeat(99) + "1" + ")".repeat(99))).toBe("1");
    expect(value("=" + "(".repeat(100) + "1" + ")".repeat(100))).toBe("#ERROR!");
    expect(value("=" + "(".repeat(200000) + "1" + ")".repeat(200000))).toBe("#ERROR!");
    expect(value("=" + "1+".repeat(1000) + "1")).toBe("1001");
    expect(value("=" + "1+".repeat(4000) + "1")).toBe("#ERROR!");
    expect(value("=" + "1+".repeat(5000) + "1")).toBe("#ERROR!");
  });

  it("evaluates a long chain without overflowing", () => {
    const sheet = new Sheet();
    for (let r = 0; r < MAX_ROWS; r++) sheet.set(r, 0, r === MAX_ROWS - 1 ? "1" : `=A${r + 2}+1`);
    expect(sheet.evaluate()[0][0]).toEqual({ kind: "number", number: MAX_ROWS });
  });
});

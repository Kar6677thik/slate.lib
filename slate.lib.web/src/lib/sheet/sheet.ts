// Spreadsheets in notes: a ```sheet block holds each cell's input as CSV, and formulas start with =. This is the web
// app's copy of Slate.Lib.Core/Sheets.cs; both are checked against tests/fixtures/sheet-cases.json, so change them together.

export type SheetValue =
  | { kind: "empty" }
  | { kind: "number"; number: number }
  | { kind: "text"; text: string }
  | { kind: "boolean"; boolean: boolean }
  | { kind: "error"; text: string };

export const MAX_ROWS = 1000;
export const MAX_COLUMNS = 100;
// How deep evaluation may go, counting each cell a formula waits on and each operation inside a formula: enough for a
// chain of 1,000 cells, and a bound on the stack. Sheets.cs matches.
const MAX_DEPTH = 2500;
/** The longest formula, as in Excel. */
export const MAX_FORMULA_LENGTH = 8192;
// How deeply brackets, functions and signs may nest in one formula.
const MAX_NESTING = 100;
// How many range cells one evaluation may visit in all (a full-sheet total is 100,000), and how long text from & or
// CONCAT may grow, each value and all together: past these the formula reads #ERROR! or #VALUE!. Sheets.cs matches.
const MAX_WORK = 2_000_000;
const MAX_TEXT = 32_767;
const MAX_GENERATED = 8_000_000;
class WorkLimit extends Error {}

const EMPTY: SheetValue = { kind: "empty" };
const num = (n: number): SheetValue => (Number.isFinite(n) ? { kind: "number", number: n } : err("#NUM!"));
const txt = (text: string): SheetValue => ({ kind: "text", text });
const bool = (b: boolean): SheetValue => ({ kind: "boolean", boolean: b });
const err = (code: string): SheetValue => ({ kind: "error", text: code });
const isError = (v: SheetValue): v is { kind: "error"; text: string } => v.kind === "error";

/** The value as the grid shows it (Excel's General format, to 15 significant digits). */
export function display(value: SheetValue): string {
  switch (value.kind) {
    case "number":
      return formatNumber(value.number);
    case "boolean":
      return value.boolean ? "TRUE" : "FALSE";
    case "empty":
      return "";
    default:
      return value.text;
  }
}

export function formatNumber(value: number): string {
  if (value === 0) return "0";
  const rounded = Number(value.toPrecision(15));
  const magnitude = Math.abs(rounded);
  if (magnitude >= 1e-6 && magnitude < 1e15) {
    const decimals = Math.max(0, 14 - Math.floor(Math.log10(magnitude)));
    let text = rounded.toFixed(Math.min(decimals, 20));
    if (text.includes(".")) text = text.replace(/0+$/, "").replace(/\.$/, "");
    return text === "-0" ? "0" : text;
  }
  const [mantissa, exponent] = rounded.toExponential(14).split("e");
  const trimmed = mantissa.includes(".") ? mantissa.replace(/0+$/, "").replace(/\.$/, "") : mantissa;
  return `${trimmed}E${exponent}`;
}

const numberPattern = /^[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$/;

export function toNumber(text: string): number | null {
  const trimmed = text.trim();
  if (!numberPattern.test(trimmed)) return null;
  const value = Number(trimmed);
  return Number.isFinite(value) ? value : null;
}

/** A literal input's value: a number, TRUE/FALSE, or text ('text keeps the text after the quote). */
export function literal(input: string): SheetValue {
  if (input.length === 0) return EMPTY;
  if (input[0] === "'") return txt(input.slice(1));
  const n = toNumber(input);
  if (n !== null) return num(n);
  const upper = input.trim().toUpperCase();
  if (upper === "TRUE") return bool(true);
  if (upper === "FALSE") return bool(false);
  return txt(input);
}

// ---- Grid and CSV ----

export class Sheet {
  rows: string[][] = [];

  get rowCount() {
    return this.rows.length;
  }

  get columnCount() {
    return this.rows.reduce((max, row) => Math.max(max, row.length), 0);
  }

  input(row: number, column: number) {
    return this.rows[row]?.[column] ?? "";
  }

  set(row: number, column: number, input: string) {
    if (row < 0 || row >= MAX_ROWS || column < 0 || column >= MAX_COLUMNS)
      throw new RangeError(`A sheet holds at most ${MAX_ROWS} rows and ${MAX_COLUMNS} columns.`);
    while (this.rows.length <= row) this.rows.push([]);
    const cells = this.rows[row];
    while (cells.length <= column) cells.push("");
    cells[column] = input;
  }

  clone() {
    const copy = new Sheet();
    copy.rows = this.rows.map((row) => [...row]);
    return copy;
  }

  static parse(csv: string): Sheet {
    const sheet = new Sheet();
    let row: string[] = [];
    let field = "";
    let quoted = false;
    let any = false;
    const add = (cells: string[]) => {
      if (sheet.rows.length >= MAX_ROWS) throw new Error(`A sheet holds at most ${MAX_ROWS} rows.`);
      if (cells.length > MAX_COLUMNS) throw new Error(`A sheet holds at most ${MAX_COLUMNS} columns.`);
      sheet.rows.push(cells);
    };
    for (let i = 0; i < csv.length; i++) {
      const c = csv[i];
      if (quoted) {
        if (c === '"') {
          if (csv[i + 1] === '"') {
            field += '"';
            i++;
          } else quoted = false;
        } else field += c;
        continue;
      }
      if (c === '"' && field.length === 0) {
        quoted = true;
        any = true;
      } else if (c === ",") {
        row.push(field);
        field = "";
        any = true;
      } else if (c === "\n" || c === "\r") {
        if (c === "\r" && csv[i + 1] === "\n") i++;
        row.push(field);
        field = "";
        add(row);
        row = [];
        any = false;
      } else {
        field += c;
        any = true;
      }
    }
    if (any || field.length > 0) {
      row.push(field);
      add(row);
    }
    while (sheet.rows.length > 0 && sheet.rows.at(-1)!.every((cell) => cell === "")) sheet.rows.pop();
    return sheet;
  }

  toCsv(): string {
    const lines = this.rows.map((row) => {
      let last = row.length - 1;
      while (last >= 0 && row[last] === "") last--;
      return row.slice(0, last + 1).map(quote).join(",");
    });
    while (lines.length > 0 && lines.at(-1) === "") lines.pop();
    return lines.join("\n");
  }

  evaluate(): SheetValue[][] {
    const evaluator = new Evaluator(this);
    const width = this.columnCount;
    return this.rows.map((_, r) => Array.from({ length: width }, (_, c) => evaluator.cell(r, c, 0)));
  }
}

function quote(cell: string) {
  return /[,"\n\r]/.test(cell) || cell !== cell.trim() ? `"${cell.replace(/"/g, '""')}"` : cell;
}

// ---- Addresses ----

export function columnName(column: number) {
  let name = "";
  for (let n = column + 1; n > 0; n = Math.floor((n - 1) / 26)) name = String.fromCharCode(65 + ((n - 1) % 26)) + name;
  return name;
}

export function address(row: number, column: number) {
  return columnName(column) + (row + 1);
}

export function parseAddress(text: string): { row: number; column: number } | null {
  const match = /^\$?([A-Za-z]{1,3})\$?([0-9]{1,7})$/.exec(text);
  if (!match) return null;
  let column = 0;
  for (const c of match[1].toUpperCase()) column = column * 26 + (c.charCodeAt(0) - 64);
  const row = Number(match[2]) - 1;
  return row >= 0 ? { row, column: column - 1 } : null;
}

// ---- Formula syntax ----

type Node =
  | { t: "const"; value: SheetValue }
  | { t: "ref"; row: number; column: number }
  | { t: "range"; top: number; left: number; rows: number; columns: number }
  | { t: "unary"; op: "-" | "%"; operand: Node }
  | { t: "binary"; op: string; left: Node; right: Node }
  | { t: "call"; name: string; args: Node[] };

class SyntaxError_ extends Error {}

function tokenize(text: string): string[] {
  const tokens: string[] = [];
  let i = 0;
  const digit = (c: string | undefined) => c !== undefined && c >= "0" && c <= "9";
  const letter = (c: string | undefined) => c !== undefined && /[A-Za-z]/.test(c);
  while (i < text.length) {
    const c = text[i];
    if (/\s/.test(c)) {
      i++;
      continue;
    }
    if (c === '"') {
      let value = '"';
      i++;
      for (;;) {
        if (i >= text.length) throw new SyntaxError_();
        if (text[i] === '"') {
          if (text[i + 1] === '"') {
            value += '"';
            i += 2;
            continue;
          }
          i++;
          break;
        }
        value += text[i++];
      }
      tokens.push(value);
      continue;
    }
    if (digit(c) || (c === "." && digit(text[i + 1]))) {
      const start = i;
      while (i < text.length && (digit(text[i]) || text[i] === ".")) i++;
      if (
        (text[i] === "e" || text[i] === "E") &&
        (digit(text[i + 1]) || ((text[i + 1] === "+" || text[i + 1] === "-") && digit(text[i + 2])))
      ) {
        i += 2;
        while (i < text.length && digit(text[i])) i++;
      }
      tokens.push("#" + text.slice(start, i));
      continue;
    }
    if (letter(c) || c === "$" || c === "_") {
      const start = i;
      while (i < text.length && (letter(text[i]) || digit(text[i]) || "$_.".includes(text[i]))) i++;
      tokens.push("@" + text.slice(start, i));
      continue;
    }
    const two = text.slice(i, i + 2);
    if (two === "<=" || two === ">=" || two === "<>") {
      tokens.push(two);
      i += 2;
      continue;
    }
    if ("+-*/^&=<>(),:%".includes(c)) {
      tokens.push(c);
      i++;
      continue;
    }
    throw new SyntaxError_();
  }
  return tokens;
}

function parseFormula(formula: string): Node {
  let tokens: string[];
  let at = 0;
  let nesting = 0;
  const peek = () => tokens[at];
  const next = () => {
    if (at >= tokens.length) throw new SyntaxError_();
    return tokens[at++];
  };
  const comparison = (): Node => {
    let left = concat();
    while (["=", "<>", "<", ">", "<=", ">="].includes(peek())) {
      const op = next();
      left = { t: "binary", op, left, right: concat() };
    }
    return left;
  };
  const concat = (): Node => {
    let left = additive();
    while (peek() === "&") {
      next();
      left = { t: "binary", op: "&", left, right: additive() };
    }
    return left;
  };
  const additive = (): Node => {
    let left = term();
    while (peek() === "+" || peek() === "-") {
      const op = next();
      left = { t: "binary", op, left, right: term() };
    }
    return left;
  };
  const term = (): Node => {
    let left = power();
    while (peek() === "*" || peek() === "/") {
      const op = next();
      left = { t: "binary", op, left, right: power() };
    }
    return left;
  };
  const power = (): Node => {
    let left = prefix();
    while (peek() === "^") {
      next();
      left = { t: "binary", op: "^", left, right: prefix() };
    }
    return left;
  };
  // Negation binds tighter than ^, as in Excel: -2^2 is 4.
  // Every bracket, function and sign nests through here, so this is where nesting is counted.
  const prefix = (): Node => {
    if (++nesting > MAX_NESTING) throw new SyntaxError_();
    try {
      if (peek() === "-") {
        next();
        return { t: "unary", op: "-", operand: prefix() };
      }
      if (peek() === "+") {
        next();
        return prefix();
      }
      let node = primary();
      while (peek() === "%") {
        next();
        node = { t: "unary", op: "%", operand: node };
      }
      return node;
    } finally {
      nesting--;
    }
  };
  const primary = (): Node => {
    const token = next();
    if (token === "(") {
      const inner = comparison();
      if (next() !== ")") throw new SyntaxError_();
      return inner;
    }
    if (token[0] === '"') return { t: "const", value: txt(token.slice(1)) };
    if (token[0] === "#") {
      const n = toNumber(token.slice(1));
      if (n === null) throw new SyntaxError_();
      return { t: "const", value: num(n) };
    }
    if (token[0] !== "@") throw new SyntaxError_();
    const name = token.slice(1);
    if (peek() === "(") {
      next();
      const args: Node[] = [];
      if (peek() !== ")") {
        args.push(comparison());
        while (peek() === ",") {
          next();
          args.push(comparison());
        }
      }
      if (next() !== ")") throw new SyntaxError_();
      return { t: "call", name: name.toUpperCase(), args };
    }
    const start = parseAddress(name);
    if (start) {
      if (peek() === ":") {
        next();
        const end = next();
        const finish = end[0] === "@" ? parseAddress(end.slice(1)) : null;
        if (!finish) throw new SyntaxError_();
        if (Math.max(start.row, finish.row) >= MAX_ROWS || Math.max(start.column, finish.column) >= MAX_COLUMNS)
          return { t: "const", value: err("#REF!") };
        return {
          t: "range",
          top: Math.min(start.row, finish.row),
          left: Math.min(start.column, finish.column),
          rows: Math.abs(finish.row - start.row) + 1,
          columns: Math.abs(finish.column - start.column) + 1,
        };
      }
      return { t: "ref", row: start.row, column: start.column };
    }
    if (name.toUpperCase() === "TRUE") return { t: "const", value: bool(true) };
    if (name.toUpperCase() === "FALSE") return { t: "const", value: bool(false) };
    return { t: "const", value: err("#NAME?") };
  };
  try {
    if (formula.length + 1 > MAX_FORMULA_LENGTH) throw new SyntaxError_();
    tokens = tokenize(formula);
    const node = comparison();
    if (at !== tokens.length) throw new SyntaxError_();
    return node;
  } catch (e) {
    if (e instanceof SyntaxError_) return { t: "const", value: err("#ERROR!") };
    throw e;
  }
}

// ---- Evaluation ----

const asNumber = (v: SheetValue): SheetValue => {
  switch (v.kind) {
    case "number":
    case "error":
      return v;
    case "empty":
      return num(0);
    case "boolean":
      return num(v.boolean ? 1 : 0);
    default: {
      const n = toNumber(v.text);
      return n === null ? err("#VALUE!") : num(n);
    }
  }
};

const truth = (v: SheetValue): SheetValue => {
  switch (v.kind) {
    case "boolean":
    case "error":
      return v;
    case "empty":
      return bool(false);
    case "number":
      return bool(v.number !== 0);
    default: {
      const upper = v.text.trim().toUpperCase();
      return upper === "TRUE" ? bool(true) : upper === "FALSE" ? bool(false) : err("#VALUE!");
    }
  }
};

const n = (v: SheetValue) => (v as { number: number }).number;
const b = (v: SheetValue) => (v as { boolean: boolean }).boolean;

function blank(kind: SheetValue["kind"]): SheetValue {
  return kind === "text" ? txt("") : kind === "boolean" ? bool(false) : num(0);
}

// Excel's order: numbers, then text (ignoring case), then FALSE, TRUE. An empty cell compares as the other side's kind.
function compare(a: SheetValue, c: SheetValue): number {
  if (a.kind === "empty") a = blank(c.kind);
  if (c.kind === "empty") c = blank(a.kind);
  const rank = (v: SheetValue) => (v.kind === "number" ? 0 : v.kind === "text" ? 1 : 2);
  if (rank(a) !== rank(c)) return Math.sign(rank(a) - rank(c));
  if (a.kind === "number") return Math.sign(n(a) - n(c));
  if (a.kind === "text") {
    const x = a.text.toUpperCase();
    const y = (c as { text: string }).text.toUpperCase();
    return x < y ? -1 : x > y ? 1 : 0;
  }
  return Math.sign(Number(b(a)) - Number(b(c)));
}

function median(numbers: number[]) {
  numbers.sort((x, y) => x - y);
  const middle = Math.floor(numbers.length / 2);
  return numbers.length % 2 === 1 ? numbers[middle] : (numbers[middle - 1] + numbers[middle]) / 2;
}

function matches(value: SheetValue, criterion: SheetValue): boolean {
  let op = "=";
  let target = criterion;
  if (criterion.kind === "text") {
    let text = criterion.text;
    for (const candidate of ["<=", ">=", "<>", "<", ">", "="])
      if (text.startsWith(candidate)) {
        op = candidate;
        text = text.slice(candidate.length);
        break;
      }
    const parsed = toNumber(text);
    target =
      parsed !== null
        ? num(parsed)
        : text.toUpperCase() === "TRUE"
          ? bool(true)
          : text.toUpperCase() === "FALSE"
            ? bool(false)
            : txt(text);
  }
  if (value.kind === "error") return false;
  if (target.kind === "text" && target.text.length === 0) {
    const blankCell = value.kind === "empty" || (value.kind === "text" && value.text.length === 0);
    return op === "=" ? blankCell : op === "<>" && !blankCell;
  }
  if (value.kind !== target.kind) return op === "<>";
  const order = compare(value, target);
  return op === "="
    ? order === 0
    : op === "<>"
      ? order !== 0
      : op === "<"
        ? order < 0
        : op === ">"
          ? order > 0
          : op === "<="
            ? order <= 0
            : order >= 0;
}

class Evaluator {
  private done = new Map<number, SheetValue>();
  private visiting = new Set<number>();
  private parsed = new Map<string, Node>();
  private work = 0;
  private generated = 0;
  constructor(private sheet: Sheet) {}

  // Text made by joining, within the limits on each value and on all of them.
  private joined(parts: string[]): SheetValue {
    const length = parts.reduce((total, part) => total + part.length, 0);
    if (length > MAX_TEXT || this.generated + length > MAX_GENERATED) return err("#VALUE!");
    this.generated += length;
    return txt(parts.join(""));
  }

  cell(row: number, column: number, depth: number): SheetValue {
    if (row < 0 || row >= MAX_ROWS || column < 0 || column >= MAX_COLUMNS) return err("#REF!");
    const key = row * MAX_COLUMNS + column;
    const known = this.done.get(key);
    if (known) return known;
    const input = this.sheet.input(row, column);
    if (!input.startsWith("=")) return literal(input);
    if (depth > MAX_DEPTH) return err("#ERROR!");
    if (this.visiting.has(key)) return err("#CIRC!");
    this.visiting.add(key);
    let value: SheetValue;
    try {
      let node = this.parsed.get(input);
      if (!node) this.parsed.set(input, (node = parseFormula(input.slice(1))));
      value = this.eval(node, depth + 1);
    } catch (error) {
      // The evaluation's range budget ran out inside this formula.
      if (!(error instanceof WorkLimit)) throw error;
      value = err("#ERROR!");
    } finally {
      this.visiting.delete(key);
    }
    this.done.set(key, value);
    return value;
  }

  private eval(node: Node, depth: number): SheetValue {
    if (depth > MAX_DEPTH) return err("#ERROR!");
    switch (node.t) {
      case "const":
        return node.value;
      case "ref":
        return this.cell(node.row, node.column, depth);
      case "range":
        return node.rows === 1 && node.columns === 1 ? this.cell(node.top, node.left, depth) : err("#VALUE!");
      case "unary": {
        const v = asNumber(this.eval(node.operand, depth + 1));
        if (isError(v)) return v;
        return node.op === "-" ? num(-n(v)) : num(n(v) / 100);
      }
      case "binary":
        return this.binary(node.op, node.left, node.right, depth + 1);
      case "call":
        return this.call(node.name, node.args, depth + 1);
    }
  }

  private binary(op: string, l: Node, r: Node, depth: number): SheetValue {
    const left = this.eval(l, depth);
    const right = this.eval(r, depth);
    if (isError(left)) return left;
    if (isError(right)) return right;
    if (op === "&") return this.joined([display(left), display(right)]);
    if (["=", "<>", "<", ">", "<=", ">="].includes(op)) {
      const order = compare(left, right);
      return bool(
        op === "=" ? order === 0 : op === "<>" ? order !== 0 : op === "<" ? order < 0 : op === ">" ? order > 0 : op === "<=" ? order <= 0 : order >= 0,
      );
    }
    const a = asNumber(left);
    if (isError(a)) return a;
    const c = asNumber(right);
    if (isError(c)) return c;
    switch (op) {
      case "+":
        return num(n(a) + n(c));
      case "-":
        return num(n(a) - n(c));
      case "*":
        return num(n(a) * n(c));
      case "/":
        return n(c) === 0 ? err("#DIV/0!") : num(n(a) / n(c));
      case "^":
        return num(Math.pow(n(a), n(c)));
      default:
        return err("#ERROR!");
    }
  }

  // Every value an argument stands for: each cell of a range (flagged), or the argument's own value.
  private *values(node: Node, depth: number): Generator<[SheetValue, boolean]> {
    if (node.t === "range") {
      this.work += node.rows * node.columns;
      if (this.work > MAX_WORK) throw new WorkLimit();
      for (let r = node.top; r < node.top + node.rows; r++)
        for (let c = node.left; c < node.left + node.columns; c++) yield [this.cell(r, c, depth), true];
    } else if (node.t === "ref") yield [this.cell(node.row, node.column, depth), true];
    else yield [this.eval(node, depth), false];
  }

  private call(name: string, args: Node[], depth: number): SheetValue {
    const arg = (i: number) => this.eval(args[i], depth);
    const count = (min: number, max: number) => args.length >= min && args.length <= max;
    switch (name) {
      case "SUM":
      case "PRODUCT":
      case "AVERAGE":
      case "MIN":
      case "MAX":
      case "MEDIAN":
      case "COUNT": {
        const numbers: number[] = [];
        for (const a of args)
          for (const [value, fromRange] of this.values(a, depth)) {
            if (name === "COUNT") {
              if (value.kind === "number") numbers.push(value.number);
              continue;
            }
            if (isError(value)) return value;
            if (fromRange) {
              if (value.kind === "number") numbers.push(value.number);
              continue;
            }
            const v = asNumber(value);
            if (isError(v)) return v;
            numbers.push(n(v));
          }
        const sum = () => numbers.reduce((x, y) => x + y, 0);
        switch (name) {
          case "SUM":
            return num(sum());
          case "PRODUCT":
            return num(numbers.length === 0 ? 0 : numbers.reduce((x, y) => x * y, 1));
          case "AVERAGE":
            return numbers.length === 0 ? err("#DIV/0!") : num(sum() / numbers.length);
          case "MIN":
            return num(numbers.length === 0 ? 0 : numbers.reduce((x, y) => Math.min(x, y)));
          case "MAX":
            return num(numbers.length === 0 ? 0 : numbers.reduce((x, y) => Math.max(x, y)));
          case "MEDIAN":
            return numbers.length === 0 ? err("#NUM!") : num(median(numbers));
          default:
            return num(numbers.length);
        }
      }
      case "COUNTA": {
        let total = 0;
        for (const a of args) for (const [value] of this.values(a, depth)) if (value.kind !== "empty") total++;
        return num(total);
      }
      case "IF": {
        if (!count(2, 3)) return err("#VALUE!");
        const test = truth(arg(0));
        if (isError(test)) return test;
        return b(test) ? arg(1) : args.length === 3 ? arg(2) : bool(false);
      }
      case "IFERROR": {
        if (!count(2, 2)) return err("#VALUE!");
        const value = arg(0);
        return isError(value) ? arg(1) : value;
      }
      case "AND":
      case "OR": {
        let seen = false;
        let result = name === "AND";
        for (const a of args)
          for (const [value, fromRange] of this.values(a, depth)) {
            if (isError(value)) return value;
            if (fromRange && (value.kind === "empty" || value.kind === "text")) continue;
            const t = truth(value);
            if (isError(t)) return t;
            seen = true;
            result = name === "AND" ? result && b(t) : result || b(t);
          }
        return seen ? bool(result) : err("#VALUE!");
      }
      case "NOT": {
        if (!count(1, 1)) return err("#VALUE!");
        const t = truth(arg(0));
        return isError(t) ? t : bool(!b(t));
      }
      case "ROUND":
      case "ROUNDUP":
      case "ROUNDDOWN": {
        if (!count(1, 2)) return err("#VALUE!");
        const x = asNumber(arg(0));
        if (isError(x)) return x;
        const digits = args.length === 2 ? asNumber(arg(1)) : num(0);
        if (isError(digits)) return digits;
        const factor = Math.pow(10, Math.trunc(n(digits)));
        const scaled = Math.abs(n(x)) * factor;
        const magnitude = name === "ROUND" ? Math.floor(scaled + 0.5) : name === "ROUNDUP" ? Math.ceil(scaled) : Math.floor(scaled);
        return num((Math.sign(n(x)) * magnitude) / factor);
      }
      case "ABS":
      case "SQRT": {
        if (!count(1, 1)) return err("#VALUE!");
        const x = asNumber(arg(0));
        if (isError(x)) return x;
        if (name === "ABS") return num(Math.abs(n(x)));
        return n(x) < 0 ? err("#NUM!") : num(Math.sqrt(n(x)));
      }
      case "MOD": {
        if (!count(2, 2)) return err("#VALUE!");
        const a = asNumber(arg(0));
        if (isError(a)) return a;
        const c = asNumber(arg(1));
        if (isError(c)) return c;
        return n(c) === 0 ? err("#DIV/0!") : num(n(a) - n(c) * Math.floor(n(a) / n(c)));
      }
      case "CONCAT":
      case "CONCATENATE": {
        const parts: string[] = [];
        let length = 0;
        for (const a of args)
          for (const [value] of this.values(a, depth)) {
            if (isError(value)) return value;
            const part = display(value);
            length += part.length;
            if (length > MAX_TEXT) return err("#VALUE!");
            parts.push(part);
          }
        return this.joined(parts);
      }
      case "LEN":
      case "UPPER":
      case "LOWER":
      case "TRIM": {
        if (!count(1, 1)) return err("#VALUE!");
        const value = arg(0);
        if (isError(value)) return value;
        const text = display(value);
        return name === "LEN"
          ? num(text.length)
          : name === "UPPER"
            ? txt(text.toUpperCase())
            : name === "LOWER"
              ? txt(text.toLowerCase())
              : txt(text.replace(/^ +| +$/g, "").replace(/ {2,}/g, " "));
      }
      case "LEFT":
      case "RIGHT": {
        if (!count(1, 2)) return err("#VALUE!");
        const value = arg(0);
        if (isError(value)) return value;
        const length = args.length === 2 ? asNumber(arg(1)) : num(1);
        if (isError(length)) return length;
        if (n(length) < 0) return err("#VALUE!");
        const text = display(value);
        const k = Math.min(text.length, Math.floor(n(length)));
        return txt(name === "LEFT" ? text.slice(0, k) : text.slice(text.length - k));
      }
      case "COUNTIF":
      case "SUMIF": {
        if (name === "COUNTIF" ? !count(2, 2) : !count(2, 3)) return err("#VALUE!");
        if (args[0].t !== "range" && args[0].t !== "ref") return err("#VALUE!");
        const criterion = arg(1);
        if (isError(criterion)) return criterion;
        const target = args.length === 3 ? args[2] : args[0];
        if (target.t !== "range" && target.t !== "ref") return err("#VALUE!");
        const tested = [...this.values(args[0], depth)].map(([v]) => v);
        // The sum range takes the tested range's shape from its own top-left cell, and only the cells whose tested
        // value matches are worked out, as in Excel.
        const [top, left] = target.t === "range" ? [target.top, target.left] : [target.row, target.column];
        const columns = args[0].t === "range" ? args[0].columns : 1;
        let total = 0;
        let sum = 0;
        tested.forEach((value, i) => {
          if (!matches(value, criterion)) return;
          total++;
          if (name === "COUNTIF") return;
          const s = this.cell(top + Math.floor(i / columns), left + (i % columns), depth);
          if (s.kind === "number") sum += s.number;
        });
        return num(name === "COUNTIF" ? total : sum);
      }
      default:
        return err("#NAME?");
    }
  }
}

// ---- Sheet blocks in Markdown ----

export type SheetBlock = { start: number; end: number; header: boolean; csv: string };

/** The block's Markdown for this CSV, with a fence longer than any backtick run at the start of its lines. */
export function renderBlock(csv: string, header: boolean) {
  let longest = 0;
  for (const m of csv.matchAll(/^ {0,3}(`+)/gm)) longest = Math.max(longest, m[1].length);
  const fence = "`".repeat(Math.max(3, longest + 1));
  return `${fence}sheet${header ? " header" : ""}\n${csv}${csv.length > 0 ? "\n" : ""}${fence}`;
}

/** Whether a fenced block's info string makes it a sheet, and with a header row. */
export function sheetInfo(info: string | undefined | null): { header: boolean } | null {
  const words = (info ?? "").trim().split(/[ \t]+/);
  if (words[0] !== "sheet") return null;
  return { header: words.slice(1).some((w) => w.toLowerCase() === "header") };
}

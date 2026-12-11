using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Slate.Lib.Core;

// Spreadsheets in notes (phase 4 of docs/STORAGE.md). A sheet is a fenced block in a note's Markdown:
//
//   ```sheet            (or ```sheet header, when the first row names the columns)
//   Item,Cost
//   Rent,1200
//   Total,=SUM(B2:B2)
//   ```
//
// The block holds each cell's input as CSV: a number, TRUE or FALSE, text (a leading ' keeps text that looks like a
// number), or a formula starting with =. The web app's grid (slate.lib.web/src/lib/sheet) and this file evaluate formulas
// the same way; tests/fixtures/sheet-cases.json holds the cases both are checked against.

public enum SheetValueKind { Empty, Number, Text, Boolean, Error }

/// <summary>A cell's value: empty, a number, text, TRUE/FALSE, or an error such as #DIV/0!.</summary>
public readonly record struct SheetValue(SheetValueKind Kind, double Number = 0, string Text = "", bool Boolean = false)
{
    public static readonly SheetValue Empty = new(SheetValueKind.Empty);
    public static SheetValue Of(double value) => double.IsFinite(value) ? new(SheetValueKind.Number, Number: value) : Error("#NUM!");
    public static SheetValue Of(string value) => new(SheetValueKind.Text, Text: value);
    public static SheetValue Of(bool value) => new(SheetValueKind.Boolean, Boolean: value);
    public static SheetValue Error(string code) => new(SheetValueKind.Error, Text: code);
    public bool IsError => Kind == SheetValueKind.Error;

    /// <summary>The value as the grid shows it (Excel's General format, to 15 significant digits).</summary>
    public string Display => Kind switch
    {
        SheetValueKind.Number => Sheet.FormatNumber(Number),
        SheetValueKind.Boolean => Boolean ? "TRUE" : "FALSE",
        SheetValueKind.Empty => "",
        _ => Text,
    };
}

/// <summary>A grid of cell inputs, at most <see cref="MaxRows"/> by <see cref="MaxColumns"/>.</summary>
public sealed class Sheet
{
    public const int MaxRows = 1000;
    public const int MaxColumns = 100;
    // How deep evaluation may go, counting each cell a formula waits on and each operation inside a formula: enough for
    // a chain of 1,000 cells, and a bound on the stack either evaluator needs. The web's evaluator (sheet.ts) matches.
    private const int MaxDepth = 2500;
    /// <summary>The longest formula, as in Excel.</summary>
    public const int MaxFormulaLength = 8192;
    // How deeply brackets, functions and signs may nest in one formula.
    private const int MaxNesting = 100;
    // How many range cells one evaluation may visit in all (a full-sheet total is 100,000), and how long text from & or
    // CONCAT may grow, each value and all together: past these the formula reads #ERROR! or #VALUE!. sheet.ts matches.
    private const long MaxWork = 2_000_000;
    private const int MaxText = 32_767;
    private const long MaxGenerated = 8_000_000;
    private sealed class WorkLimitException : Exception;
    private readonly List<List<string>> rows = [];

    public int RowCount => rows.Count;
    public int ColumnCount => rows.Count == 0 ? 0 : rows.Max(r => r.Count);

    public string Input(int row, int column) => row < rows.Count && column < rows[row].Count ? rows[row][column] : "";

    public void Set(int row, int column, string input)
    {
        if (row is < 0 or >= MaxRows || column is < 0 or >= MaxColumns) throw new ArgumentOutOfRangeException(nameof(row), $"A sheet holds at most {MaxRows} rows and {MaxColumns} columns.");
        if (input.Contains('\0')) throw new ArgumentException("A cell can't hold a NUL character.");
        while (rows.Count <= row) rows.Add([]);
        var cells = rows[row];
        while (cells.Count <= column) cells.Add("");
        cells[column] = input;
    }

    // ---- CSV ----

    /// <summary>Reads RFC 4180 CSV: commas, double quotes around fields that hold commas, quotes or line breaks.</summary>
    public static Sheet Parse(string csv)
    {
        var sheet = new Sheet();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var any = false;
        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < csv.Length && csv[i + 1] == '"') { field.Append('"'); i++; }
                    else quoted = false;
                }
                else field.Append(c);
                continue;
            }
            if (c == '"' && field.Length == 0) { quoted = true; any = true; }
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); any = true; }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                sheet.AddRow(row); row = []; any = false;
            }
            else { field.Append(c); any = true; }
        }
        if (any || field.Length > 0) { row.Add(field.ToString()); sheet.AddRow(row); }
        while (sheet.rows.Count > 0 && sheet.rows[^1].All(string.IsNullOrEmpty)) sheet.rows.RemoveAt(sheet.rows.Count - 1);
        return sheet;
    }

    private void AddRow(List<string> cells)
    {
        if (rows.Count >= MaxRows) throw new InvalidDataException($"A sheet holds at most {MaxRows} rows.");
        if (cells.Count > MaxColumns) throw new InvalidDataException($"A sheet holds at most {MaxColumns} columns.");
        rows.Add(cells);
    }

    /// <summary>Writes the grid as CSV, one line a row, without trailing empty cells or rows.</summary>
    public string ToCsv()
    {
        var lines = new List<string>();
        foreach (var row in rows)
        {
            var last = row.FindLastIndex(cell => cell.Length > 0);
            lines.Add(string.Join(',', row.Take(last + 1).Select(Quote)));
        }
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return string.Join('\n', lines);
    }

    private static string Quote(string cell) =>
        cell.IndexOfAny([',', '"', '\n', '\r']) >= 0 || cell != cell.Trim() ? "\"" + cell.Replace("\"", "\"\"") + "\"" : cell;

    // ---- Addresses ----

    private static readonly Regex AddressPattern = new(@"^\$?([A-Za-z]{1,3})\$?([0-9]{1,7})$", RegexOptions.CultureInvariant);

    public static string ColumnName(int column)
    {
        var name = "";
        for (var n = column + 1; n > 0; n = (n - 1) / 26) name = (char)('A' + (n - 1) % 26) + name;
        return name;
    }

    public static string Address(int row, int column) => ColumnName(column) + (row + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads A1 (or $A$1) as a zero-based row and column; false when it isn't an address.</summary>
    public static bool TryAddress(string text, out int row, out int column)
    {
        row = column = -1;
        var match = AddressPattern.Match(text);
        if (!match.Success) return false;
        column = 0;
        foreach (var c in match.Groups[1].Value.ToUpperInvariant()) column = column * 26 + (c - 'A' + 1);
        column--;
        row = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) - 1;
        return row >= 0;
    }

    // ---- Values ----

    private static readonly Regex NumberPattern = new(@"^[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$", RegexOptions.CultureInvariant);

    public static bool TryNumber(string text, out double value)
    {
        value = 0;
        var trimmed = text.Trim();
        return NumberPattern.IsMatch(trimmed) && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    /// <summary>A literal input's value: a number, TRUE/FALSE, or text ('text keeps the text after the quote).</summary>
    public static SheetValue Literal(string input)
    {
        if (input.Length == 0) return SheetValue.Empty;
        if (input[0] == '\'') return SheetValue.Of(input[1..]);
        if (TryNumber(input, out var number)) return SheetValue.Of(number);
        var trimmed = input.Trim();
        if (trimmed.Equals("TRUE", StringComparison.OrdinalIgnoreCase)) return SheetValue.Of(true);
        if (trimmed.Equals("FALSE", StringComparison.OrdinalIgnoreCase)) return SheetValue.Of(false);
        return SheetValue.Of(input);
    }

    /// <summary>Excel's General format: up to 15 significant digits, plain between 1e-6 and 1e15, otherwise 1.5E+20.</summary>
    public static string FormatNumber(double value)
    {
        if (value == 0) return "0";
        var rounded = double.Parse(value.ToString("G15", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        var magnitude = Math.Abs(rounded);
        if (magnitude >= 1e-6 && magnitude < 1e15)
        {
            var decimals = Math.Max(0, 14 - (int)Math.Floor(Math.Log10(magnitude)));
            var text = rounded.ToString("F" + Math.Min(decimals, 20), CultureInfo.InvariantCulture);
            if (text.Contains('.')) text = text.TrimEnd('0').TrimEnd('.');
            return text == "-0" ? "0" : text;
        }
        var exponent = rounded.ToString("0.##############E+0", CultureInfo.InvariantCulture);
        return exponent;
    }

    // ---- Evaluation ----

    /// <summary>Every cell's value, rows by columns, over the grid's extent.</summary>
    /// <summary>
    /// Computes every cell. A chain of references is followed recursively (up to 1,000 deep), which takes more stack
    /// than a thread may have (1 MB on Windows), so the work runs on a thread of its own with room for it.
    /// </summary>
    public SheetValue[][] Evaluate()
    {
        SheetValue[][]? result = null;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        var worker = new Thread(() =>
        {
            try { result = EvaluateHere(); }
            catch (Exception exception) { failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception); }
        }, 64 * 1024 * 1024) { IsBackground = true, Name = "sheet-evaluate" };
        worker.Start();
        worker.Join();
        failure?.Throw();
        return result!;
    }

    private SheetValue[][] EvaluateHere()
    {
        var evaluator = new Evaluator(this);
        var result = new SheetValue[RowCount][];
        var width = ColumnCount;
        for (var r = 0; r < RowCount; r++)
        {
            result[r] = new SheetValue[width];
            for (var c = 0; c < width; c++) result[r][c] = evaluator.Cell(r, c, 0);
        }
        return result;
    }

    private sealed class Evaluator(Sheet sheet)
    {
        private readonly Dictionary<(int, int), SheetValue> done = [];
        private readonly HashSet<(int, int)> visiting = [];
        private readonly Dictionary<string, Node> parsed = new(StringComparer.Ordinal);
        private long work;
        private long generated;

        // Text made by joining, within the limits on each value and on all of them.
        private SheetValue Joined(IReadOnlyList<string> parts)
        {
            var length = parts.Sum(part => (long)part.Length);
            if (length > MaxText || generated + length > MaxGenerated) return SheetValue.Error("#VALUE!");
            generated += length;
            return SheetValue.Of(string.Concat(parts));
        }

        public SheetValue Cell(int row, int column, int depth)
        {
            if (row is < 0 or >= MaxRows || column is < 0 or >= MaxColumns) return SheetValue.Error("#REF!");
            if (done.TryGetValue((row, column), out var known)) return known;
            var input = sheet.Input(row, column);
            if (!input.StartsWith('=')) return Literal(input);
            if (depth > MaxDepth) return SheetValue.Error("#ERROR!");
            if (!visiting.Add((row, column))) return SheetValue.Error("#CIRC!");
            SheetValue value;
            try
            {
                if (!parsed.TryGetValue(input, out var node)) parsed[input] = node = Parser.Parse(input[1..]);
                value = Eval(node, depth + 1);
            }
            // The evaluation's range budget ran out inside this formula.
            catch (WorkLimitException) { value = SheetValue.Error("#ERROR!"); }
            finally { visiting.Remove((row, column)); }
            // A cell caught in a cycle reads as #CIRC! everywhere; anything else is remembered.
            done[(row, column)] = value;
            return value;
        }

        private SheetValue Eval(Node node, int depth) => depth > MaxDepth ? SheetValue.Error("#ERROR!") : node switch
        {
            Constant constant => constant.Value,
            Reference reference => Cell(reference.Row, reference.Column, depth),
            RangeNode range => range.Rows == 1 && range.Columns == 1 ? Cell(range.Top, range.Left, depth) : SheetValue.Error("#VALUE!"),
            Unary unary => UnaryOp(unary, depth + 1),
            Binary binary => BinaryOp(binary, depth + 1),
            Call call => Function(call, depth + 1),
            _ => SheetValue.Error("#ERROR!"),
        };

        private SheetValue UnaryOp(Unary unary, int depth)
        {
            var value = Number(Eval(unary.Operand, depth));
            if (value.IsError) return value;
            return unary.Op switch { '-' => SheetValue.Of(-value.Number), '%' => SheetValue.Of(value.Number / 100), _ => value };
        }

        private SheetValue BinaryOp(Binary binary, int depth)
        {
            var left = Eval(binary.Left, depth);
            var right = Eval(binary.Right, depth);
            if (left.IsError) return left;
            if (right.IsError) return right;
            if (binary.Op == "&") return Joined([Text(left), Text(right)]);
            if (binary.Op is "=" or "<>" or "<" or ">" or "<=" or ">=")
            {
                var order = Compare(left, right);
                return SheetValue.Of(binary.Op switch { "=" => order == 0, "<>" => order != 0, "<" => order < 0, ">" => order > 0, "<=" => order <= 0, _ => order >= 0 });
            }
            var a = Number(left);
            if (a.IsError) return a;
            var b = Number(right);
            if (b.IsError) return b;
            return binary.Op switch
            {
                "+" => SheetValue.Of(a.Number + b.Number),
                "-" => SheetValue.Of(a.Number - b.Number),
                "*" => SheetValue.Of(a.Number * b.Number),
                "/" => b.Number == 0 ? SheetValue.Error("#DIV/0!") : SheetValue.Of(a.Number / b.Number),
                "^" => SheetValue.Of(Math.Pow(a.Number, b.Number)),
                _ => SheetValue.Error("#ERROR!"),
            };
        }

        // Every value an argument stands for: each cell of a range (flagged), or the argument's own value.
        private IEnumerable<(SheetValue Value, bool FromRange)> Values(Node node, int depth)
        {
            if (node is RangeNode range)
            {
                work += (long)range.Rows * range.Columns;
                if (work > MaxWork) throw new WorkLimitException();
                for (var r = range.Top; r < range.Top + range.Rows; r++)
                    for (var c = range.Left; c < range.Left + range.Columns; c++)
                        yield return (Cell(r, c, depth), true);
            }
            else if (node is Reference reference) yield return (Cell(reference.Row, reference.Column, depth), true);
            else yield return (Eval(node, depth), false);
        }

        private SheetValue Function(Call call, int depth)
        {
            var args = call.Args;
            SheetValue Arg(int i) => Eval(args[i], depth);
            bool Count(int min, int max) => args.Count >= min && args.Count <= max;
            switch (call.Name)
            {
                case "SUM": case "PRODUCT": case "AVERAGE": case "MIN": case "MAX": case "MEDIAN": case "COUNT":
                {
                    var numbers = new List<double>();
                    foreach (var arg in args)
                        foreach (var (value, fromRange) in Values(arg, depth))
                        {
                            if (call.Name == "COUNT") { if (value.Kind == SheetValueKind.Number) numbers.Add(value.Number); continue; }
                            if (value.IsError) return value;
                            if (fromRange) { if (value.Kind == SheetValueKind.Number) numbers.Add(value.Number); continue; }
                            var number = Number(value);
                            if (number.IsError) return number;
                            numbers.Add(number.Number);
                        }
                    return call.Name switch
                    {
                        "SUM" => SheetValue.Of(numbers.Sum()),
                        "PRODUCT" => SheetValue.Of(numbers.Count == 0 ? 0 : numbers.Aggregate(1.0, (x, y) => x * y)),
                        "AVERAGE" => numbers.Count == 0 ? SheetValue.Error("#DIV/0!") : SheetValue.Of(numbers.Sum() / numbers.Count),
                        "MIN" => SheetValue.Of(numbers.Count == 0 ? 0 : numbers.Min()),
                        "MAX" => SheetValue.Of(numbers.Count == 0 ? 0 : numbers.Max()),
                        "MEDIAN" => numbers.Count == 0 ? SheetValue.Error("#NUM!") : SheetValue.Of(Median(numbers)),
                        _ => SheetValue.Of(numbers.Count),
                    };
                }
                case "COUNTA":
                    return SheetValue.Of(args.SelectMany(arg => Values(arg, depth)).Count(v => v.Value.Kind != SheetValueKind.Empty));
                case "IF":
                {
                    if (!Count(2, 3)) return SheetValue.Error("#VALUE!");
                    var test = Truth(Arg(0));
                    if (test.IsError) return test;
                    return test.Boolean ? Arg(1) : args.Count == 3 ? Arg(2) : SheetValue.Of(false);
                }
                case "IFERROR":
                {
                    if (!Count(2, 2)) return SheetValue.Error("#VALUE!");
                    var value = Arg(0);
                    return value.IsError ? Arg(1) : value;
                }
                case "AND": case "OR":
                {
                    var seen = false;
                    var result = call.Name == "AND";
                    foreach (var arg in args)
                        foreach (var (value, fromRange) in Values(arg, depth))
                        {
                            if (value.IsError) return value;
                            if (fromRange && value.Kind is SheetValueKind.Empty or SheetValueKind.Text) continue;
                            var truth = Truth(value);
                            if (truth.IsError) return truth;
                            seen = true;
                            result = call.Name == "AND" ? result && truth.Boolean : result || truth.Boolean;
                        }
                    return seen ? SheetValue.Of(result) : SheetValue.Error("#VALUE!");
                }
                case "NOT":
                {
                    if (!Count(1, 1)) return SheetValue.Error("#VALUE!");
                    var truth = Truth(Arg(0));
                    return truth.IsError ? truth : SheetValue.Of(!truth.Boolean);
                }
                case "ROUND": case "ROUNDUP": case "ROUNDDOWN":
                {
                    if (!Count(1, 2)) return SheetValue.Error("#VALUE!");
                    var x = Number(Arg(0));
                    if (x.IsError) return x;
                    var digits = args.Count == 2 ? Number(Arg(1)) : SheetValue.Of(0);
                    if (digits.IsError) return digits;
                    var factor = Math.Pow(10, Math.Truncate(digits.Number));
                    var scaled = Math.Abs(x.Number) * factor;
                    var magnitude = call.Name switch { "ROUND" => Math.Floor(scaled + 0.5), "ROUNDUP" => Math.Ceiling(scaled), _ => Math.Floor(scaled) };
                    return SheetValue.Of(Math.Sign(x.Number) * magnitude / factor);
                }
                case "ABS": case "SQRT":
                {
                    if (!Count(1, 1)) return SheetValue.Error("#VALUE!");
                    var x = Number(Arg(0));
                    if (x.IsError) return x;
                    if (call.Name == "ABS") return SheetValue.Of(Math.Abs(x.Number));
                    return x.Number < 0 ? SheetValue.Error("#NUM!") : SheetValue.Of(Math.Sqrt(x.Number));
                }
                case "MOD":
                {
                    if (!Count(2, 2)) return SheetValue.Error("#VALUE!");
                    var a = Number(Arg(0));
                    if (a.IsError) return a;
                    var b = Number(Arg(1));
                    if (b.IsError) return b;
                    return b.Number == 0 ? SheetValue.Error("#DIV/0!") : SheetValue.Of(a.Number - b.Number * Math.Floor(a.Number / b.Number));
                }
                case "CONCAT": case "CONCATENATE":
                {
                    var parts = new List<string>();
                    var length = 0L;
                    foreach (var arg in args)
                        foreach (var (value, _) in Values(arg, depth))
                        {
                            if (value.IsError) return value;
                            var part = Text(value);
                            length += part.Length;
                            if (length > MaxText) return SheetValue.Error("#VALUE!");
                            parts.Add(part);
                        }
                    return Joined(parts);
                }
                case "LEN": case "UPPER": case "LOWER": case "TRIM":
                {
                    if (!Count(1, 1)) return SheetValue.Error("#VALUE!");
                    var value = Arg(0);
                    if (value.IsError) return value;
                    var text = Text(value);
                    return call.Name switch
                    {
                        "LEN" => SheetValue.Of(text.Length),
                        "UPPER" => SheetValue.Of(text.ToUpperInvariant()),
                        "LOWER" => SheetValue.Of(text.ToLowerInvariant()),
                        _ => SheetValue.Of(Regex.Replace(text.Trim(' '), " {2,}", " ")),
                    };
                }
                case "LEFT": case "RIGHT":
                {
                    if (!Count(1, 2)) return SheetValue.Error("#VALUE!");
                    var value = Arg(0);
                    if (value.IsError) return value;
                    var count = args.Count == 2 ? Number(Arg(1)) : SheetValue.Of(1);
                    if (count.IsError) return count;
                    if (count.Number < 0) return SheetValue.Error("#VALUE!");
                    var text = Text(value);
                    var n = (int)Math.Min(text.Length, Math.Floor(count.Number));
                    return SheetValue.Of(call.Name == "LEFT" ? text[..n] : text[^n..]);
                }
                case "COUNTIF": case "SUMIF":
                {
                    if (call.Name == "COUNTIF" ? !Count(2, 2) : !Count(2, 3)) return SheetValue.Error("#VALUE!");
                    if (args[0] is not (RangeNode or Reference)) return SheetValue.Error("#VALUE!");
                    var criterion = Arg(1);
                    if (criterion.IsError) return criterion;
                    var target = args.Count == 3 ? args[2] : args[0];
                    if (target is not (RangeNode or Reference)) return SheetValue.Error("#VALUE!");
                    var tested = Values(args[0], depth).Select(v => v.Value).ToList();
                    // The sum range takes the tested range's shape from its own top-left cell, and only the cells whose
                    // tested value matches are worked out, as in Excel.
                    var (top, left) = target switch { RangeNode r => (r.Top, r.Left), Reference x => (x.Row, x.Column), _ => (0, 0) };
                    var columns = args[0] is RangeNode shape ? shape.Columns : 1;
                    var count = 0;
                    var sum = 0.0;
                    for (var i = 0; i < tested.Count; i++)
                    {
                        if (!Matches(tested[i], criterion)) continue;
                        count++;
                        if (call.Name == "COUNTIF") continue;
                        var summed = Cell(top + i / columns, left + i % columns, depth);
                        if (summed.Kind == SheetValueKind.Number) sum += summed.Number;
                    }
                    return call.Name == "COUNTIF" ? SheetValue.Of(count) : SheetValue.Of(sum);
                }
                default:
                    return SheetValue.Error("#NAME?");
            }
        }

        private static double Median(List<double> numbers)
        {
            numbers.Sort();
            var middle = numbers.Count / 2;
            return numbers.Count % 2 == 1 ? numbers[middle] : (numbers[middle - 1] + numbers[middle]) / 2;
        }

        private static bool Matches(SheetValue value, SheetValue criterion)
        {
            var op = "=";
            SheetValue target = criterion;
            if (criterion.Kind == SheetValueKind.Text)
            {
                var text = criterion.Text;
                foreach (var candidate in new[] { "<=", ">=", "<>", "<", ">", "=" })
                    if (text.StartsWith(candidate, StringComparison.Ordinal)) { op = candidate; text = text[candidate.Length..]; break; }
                target = TryNumber(text, out var number) ? SheetValue.Of(number) : text.Equals("TRUE", StringComparison.OrdinalIgnoreCase) ? SheetValue.Of(true)
                    : text.Equals("FALSE", StringComparison.OrdinalIgnoreCase) ? SheetValue.Of(false) : SheetValue.Of(text);
            }
            if (value.IsError) return false;
            // A number criterion only matches numbers (and text only text), except that = "" matches empty cells.
            if (target.Kind == SheetValueKind.Text && target.Text.Length == 0)
                return op == "=" ? value.Kind == SheetValueKind.Empty || value is { Kind: SheetValueKind.Text, Text.Length: 0 }
                    : op == "<>" && !(value.Kind == SheetValueKind.Empty || value is { Kind: SheetValueKind.Text, Text.Length: 0 });
            var sameKind = value.Kind == target.Kind;
            if (!sameKind) return op == "<>";
            var order = Compare(value, target);
            return op switch { "=" => order == 0, "<>" => order != 0, "<" => order < 0, ">" => order > 0, "<=" => order <= 0, _ => order >= 0 };
        }

        private static SheetValue Number(SheetValue value) => value.Kind switch
        {
            SheetValueKind.Number or SheetValueKind.Error => value,
            SheetValueKind.Empty => SheetValue.Of(0),
            SheetValueKind.Boolean => SheetValue.Of(value.Boolean ? 1 : 0),
            _ => TryNumber(value.Text, out var number) ? SheetValue.Of(number) : SheetValue.Error("#VALUE!"),
        };

        private static SheetValue Truth(SheetValue value) => value.Kind switch
        {
            SheetValueKind.Boolean or SheetValueKind.Error => value,
            SheetValueKind.Empty => SheetValue.Of(false),
            SheetValueKind.Number => SheetValue.Of(value.Number != 0),
            _ => value.Text.Trim().Equals("TRUE", StringComparison.OrdinalIgnoreCase) ? SheetValue.Of(true)
                : value.Text.Trim().Equals("FALSE", StringComparison.OrdinalIgnoreCase) ? SheetValue.Of(false) : SheetValue.Error("#VALUE!"),
        };

        private static string Text(SheetValue value) => value.Display;

        // Excel's order: numbers, then text (ignoring case), then FALSE, TRUE. An empty cell compares as the other side's kind.
        private static int Compare(SheetValue a, SheetValue b)
        {
            if (a.Kind == SheetValueKind.Empty) a = Blank(b.Kind);
            if (b.Kind == SheetValueKind.Empty) b = Blank(a.Kind);
            static int Rank(SheetValue v) => v.Kind switch { SheetValueKind.Number => 0, SheetValueKind.Text => 1, _ => 2 };
            if (Rank(a) != Rank(b)) return Rank(a).CompareTo(Rank(b));
            return a.Kind switch
            {
                SheetValueKind.Number => a.Number.CompareTo(b.Number),
                SheetValueKind.Text => Math.Sign(string.CompareOrdinal(a.Text.ToUpperInvariant(), b.Text.ToUpperInvariant())),
                _ => a.Boolean.CompareTo(b.Boolean),
            };
        }

        private static SheetValue Blank(SheetValueKind kind) => kind switch
        {
            SheetValueKind.Text => SheetValue.Of(""),
            SheetValueKind.Boolean => SheetValue.Of(false),
            _ => SheetValue.Of(0),
        };
    }

    // ---- Formula syntax ----

    private abstract record Node;
    private sealed record Constant(SheetValue Value) : Node;
    private sealed record Reference(int Row, int Column) : Node;
    private sealed record RangeNode(int Top, int Left, int Rows, int Columns) : Node;
    private sealed record Unary(char Op, Node Operand) : Node;
    private sealed record Binary(string Op, Node Left, Node Right) : Node;
    private sealed record Call(string Name, IReadOnlyList<Node> Args) : Node;

    private sealed class SyntaxError : Exception;

    private sealed class Parser
    {
        private readonly List<string> tokens;
        private int at;
        private int nesting;

        private Parser(List<string> tokens) => this.tokens = tokens;

        public static Node Parse(string formula)
        {
            try
            {
                if (formula.Length + 1 > MaxFormulaLength) throw new SyntaxError();
                var parser = new Parser(Tokenize(formula));
                var node = parser.Comparison();
                if (parser.at != parser.tokens.Count) throw new SyntaxError();
                return node;
            }
            catch (SyntaxError) { return new Constant(SheetValue.Error("#ERROR!")); }
        }

        private static List<string> Tokenize(string text)
        {
            var tokens = new List<string>();
            var i = 0;
            while (i < text.Length)
            {
                var c = text[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '"')
                {
                    var value = new StringBuilder("\"");
                    i++;
                    while (true)
                    {
                        if (i >= text.Length) throw new SyntaxError();
                        if (text[i] == '"')
                        {
                            if (i + 1 < text.Length && text[i + 1] == '"') { value.Append('"'); i += 2; continue; }
                            i++;
                            break;
                        }
                        value.Append(text[i++]);
                    }
                    tokens.Add(value.ToString());
                    continue;
                }
                if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1])))
                {
                    var start = i;
                    while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] == '.')) i++;
                    if (i < text.Length && text[i] is 'e' or 'E' && i + 1 < text.Length && (char.IsAsciiDigit(text[i + 1]) || (text[i + 1] is '+' or '-' && i + 2 < text.Length && char.IsAsciiDigit(text[i + 2]))))
                    {
                        i += 2;
                        while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                    }
                    tokens.Add("#" + text[start..i]);
                    continue;
                }
                if (char.IsAsciiLetter(c) || c == '$' || c == '_')
                {
                    var start = i;
                    while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] is '$' or '_' or '.')) i++;
                    tokens.Add("@" + text[start..i]);
                    continue;
                }
                if (i + 1 < text.Length && text.Substring(i, 2) is "<=" or ">=" or "<>") { tokens.Add(text.Substring(i, 2)); i += 2; continue; }
                if ("+-*/^&=<>(),:%".Contains(c)) { tokens.Add(c.ToString()); i++; continue; }
                throw new SyntaxError();
            }
            return tokens;
        }

        private string? Peek => at < tokens.Count ? tokens[at] : null;
        private string Next() => at < tokens.Count ? tokens[at++] : throw new SyntaxError();

        private Node Comparison()
        {
            var left = Concat();
            while (Peek is "=" or "<>" or "<" or ">" or "<=" or ">=") { var op = Next(); left = new Binary(op, left, Concat()); }
            return left;
        }

        private Node Concat()
        {
            var left = Additive();
            while (Peek == "&") { Next(); left = new Binary("&", left, Additive()); }
            return left;
        }

        private Node Additive()
        {
            var left = Term();
            while (Peek is "+" or "-") { var op = Next(); left = new Binary(op, left, Term()); }
            return left;
        }

        private Node Term()
        {
            var left = Power();
            while (Peek is "*" or "/") { var op = Next(); left = new Binary(op, left, Power()); }
            return left;
        }

        private Node Power()
        {
            var left = Prefix();
            while (Peek == "^") { Next(); left = new Binary("^", left, Prefix()); }
            return left;
        }

        // Negation binds tighter than ^, as in Excel: -2^2 is 4.
        // Every bracket, function and sign nests through here, so this is where nesting is counted.
        private Node Prefix()
        {
            if (++nesting > MaxNesting) throw new SyntaxError();
            try
            {
                if (Peek == "-") { Next(); return new Unary('-', Prefix()); }
                if (Peek == "+") { Next(); return Prefix(); }
                var node = Primary();
                while (Peek == "%") { Next(); node = new Unary('%', node); }
                return node;
            }
            finally { nesting--; }
        }

        private Node Primary()
        {
            var token = Next();
            if (token == "(")
            {
                var inner = Comparison();
                if (Next() != ")") throw new SyntaxError();
                return inner;
            }
            if (token[0] == '"') return new Constant(SheetValue.Of(token[1..]));
            if (token[0] == '#')
                return TryNumber(token[1..], out var number) ? new Constant(SheetValue.Of(number)) : throw new SyntaxError();
            if (token[0] != '@') throw new SyntaxError();
            var name = token[1..];
            if (Peek == "(")
            {
                Next();
                var args = new List<Node>();
                if (Peek != ")")
                {
                    args.Add(Comparison());
                    while (Peek == ",") { Next(); args.Add(Comparison()); }
                }
                if (Next() != ")") throw new SyntaxError();
                return new Call(name.ToUpperInvariant(), args);
            }
            if (TryAddress(name, out var row, out var column))
            {
                if (Peek == ":")
                {
                    Next();
                    var end = Next();
                    if (end[0] != '@' || !TryAddress(end[1..], out var row2, out var column2)) throw new SyntaxError();
                    if (Math.Max(row, row2) >= MaxRows || Math.Max(column, column2) >= MaxColumns) return new Constant(SheetValue.Error("#REF!"));
                    return new RangeNode(Math.Min(row, row2), Math.Min(column, column2), Math.Abs(row2 - row) + 1, Math.Abs(column2 - column) + 1);
                }
                return new Reference(row, column);
            }
            if (name.Equals("TRUE", StringComparison.OrdinalIgnoreCase)) return new Constant(SheetValue.Of(true));
            if (name.Equals("FALSE", StringComparison.OrdinalIgnoreCase)) return new Constant(SheetValue.Of(false));
            return new Constant(SheetValue.Error("#NAME?"));
        }
    }
}

/// <summary>Finds and rewrites the sheet blocks in a note's Markdown.</summary>
public static class SheetBlocks
{
    /// <summary>One ```sheet block: where it is in the source (the whole block, fences included), and its CSV.</summary>
    public sealed record Block(int Start, int End, bool Header, string Csv);

    private static readonly Regex Opening = new(@"^ {0,3}(`{3,}|~{3,})[ \t]*sheet(?:[ \t]+(.*))?$", RegexOptions.CultureInvariant);

    /// <summary>The sheet blocks outside the front matter, in order. A block left open runs to the end, as in Markdown.</summary>
    public static IReadOnlyList<Block> Find(string markdown)
    {
        var blocks = new List<Block>();
        var lines = Lines(markdown);
        var i = SkipFrontMatter(lines);
        while (i < lines.Count)
        {
            var (start, text, _) = lines[i];
            // An HTML comment hides what's in it, fences included, up to the line that closes it.
            if (Regex.IsMatch(text, @"^ {0,3}<!--"))
            {
                while (i < lines.Count && !lines[i].Text.Contains("-->", StringComparison.Ordinal)) i++;
                i++;
                continue;
            }
            var fence = Regex.Match(text, @"^ {0,3}(`{3,}|~{3,})(.*)$");
            if (!fence.Success || (fence.Groups[1].Value[0] == '`' && fence.Groups[2].Value.Contains('`'))) { i++; continue; }
            var marker = fence.Groups[1].Value;
            var opening = Opening.Match(text);
            var close = i + 1;
            while (close < lines.Count && !IsClosing(lines[close].Text, marker)) close++;
            // Only a fence at the start of its line is a sheet, as the web app reads it: one indented (in a list, say) is
            // skipped over like any other code block.
            if (opening.Success && text[0] is '`' or '~')
            {
                var contentStart = i + 1 < lines.Count ? lines[i + 1].Start : markdown.Length;
                var contentEnd = close < lines.Count ? lines[close].Start : markdown.Length;
                var end = close < lines.Count ? lines[close].Start + lines[close].Text.Length : markdown.Length;
                var csv = markdown[contentStart..contentEnd].TrimEnd('\n', '\r');
                var options = opening.Groups[2].Value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                blocks.Add(new(start, end, options.Contains("header", StringComparer.OrdinalIgnoreCase), csv));
            }
            i = close + 1;
        }
        return blocks;
    }

    /// <summary>The block's Markdown for this CSV, with a fence longer than any backtick run at the start of its lines.</summary>
    public static string Render(string csv, bool header)
    {
        var longest = Regex.Matches(csv, @"(?m)^ {0,3}(`+)").Select(m => m.Groups[1].Length).DefaultIfEmpty(0).Max();
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}sheet{(header ? " header" : "")}\n{csv}{(csv.Length > 0 ? "\n" : "")}{fence}";
    }

    public static string Replace(string markdown, Block block, string csv, bool? header = null) =>
        markdown[..block.Start] + Render(csv, header ?? block.Header) + markdown[block.End..];

    private static bool IsClosing(string line, string marker)
    {
        var match = Regex.Match(line, @"^ {0,3}(`{3,}|~{3,})[ \t]*$");
        return match.Success && match.Groups[1].Value[0] == marker[0] && match.Groups[1].Value.Length >= marker.Length;
    }

    private static List<(int Start, string Text, int Next)> Lines(string text)
    {
        var lines = new List<(int, string, int)>();
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOf('\n', start);
            var next = end < 0 ? text.Length : end + 1;
            var line = text[start..(end < 0 ? text.Length : end)].TrimEnd('\r');
            lines.Add((start, line, next));
            start = next;
        }
        return lines;
    }

    private static int SkipFrontMatter(List<(int Start, string Text, int Next)> lines)
    {
        if (lines.Count == 0 || lines[0].Text.TrimStart('﻿') != "---") return 0;
        for (var i = 1; i < lines.Count; i++) if (lines[i].Text == "---") return i + 1;
        return 0;
    }
}

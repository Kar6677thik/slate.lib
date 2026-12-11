using System.Text.Json;
using Slate.Lib.Core;
using Xunit;

namespace Slate.Lib.Tests;

public sealed class SheetTests
{
    public static IEnumerable<object[]> Cases()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "tests", "fixtures", "sheet-cases.json"))) directory = directory.Parent;
        var file = Path.Combine(directory!.FullName, "tests", "fixtures", "sheet-cases.json");
        foreach (var item in JsonDocument.Parse(File.ReadAllText(file)).RootElement.EnumerateArray())
            yield return [item.GetProperty("name").GetString()!, item.GetRawText()];
    }

    // The same cases the web app's engine is checked against (slate.lib.web/tests/sheet.test.ts).
    [Theory]
    [MemberData(nameof(Cases))]
    public void FormulasEvaluateAsTheSharedCasesSay(string name, string json)
    {
        var item = JsonDocument.Parse(json).RootElement;
        var sheet = new Sheet();
        foreach (var cell in item.GetProperty("cells").EnumerateObject())
        {
            Assert.True(Sheet.TryAddress(cell.Name, out var row, out var column), cell.Name);
            sheet.Set(row, column, cell.Value.GetString()!);
        }
        var values = sheet.Evaluate();
        foreach (var expected in item.GetProperty("expect").EnumerateObject())
        {
            Sheet.TryAddress(expected.Name, out var row, out var column);
            var actual = row < values.Length && column < values[row].Length ? values[row][column] : SheetValue.Empty;
            var where = $"{name}: {expected.Name}";
            switch (expected.Value.ValueKind)
            {
                case JsonValueKind.Null: Assert.True(actual.Kind == SheetValueKind.Empty, where); break;
                case JsonValueKind.Number:
                    Assert.True(actual.Kind == SheetValueKind.Number, $"{where} is {actual.Kind} {actual.Display}");
                    Assert.Equal(expected.Value.GetDouble(), actual.Number);
                    break;
                case JsonValueKind.String:
                    Assert.True(actual.Kind == SheetValueKind.Text, $"{where} is {actual.Kind} {actual.Display}");
                    Assert.Equal(expected.Value.GetString(), actual.Text);
                    break;
                case JsonValueKind.True or JsonValueKind.False:
                    Assert.True(actual.Kind == SheetValueKind.Boolean, $"{where} is {actual.Kind} {actual.Display}");
                    Assert.Equal(expected.Value.GetBoolean(), actual.Boolean);
                    break;
                default:
                    Assert.True(actual.IsError, $"{where} is {actual.Kind} {actual.Display}");
                    Assert.Equal(expected.Value.GetProperty("error").GetString(), actual.Text);
                    break;
            }
        }
    }

    [Fact]
    public void CsvKeepsEveryCellExactly()
    {
        var sheet = new Sheet();
        sheet.Set(0, 0, "Item");
        sheet.Set(0, 1, "Note, with comma");
        sheet.Set(1, 0, "He said \"hi\"");
        sheet.Set(1, 1, "two\nlines");
        sheet.Set(2, 2, " padded ");
        sheet.Set(3, 0, "=SUM(A1,B1)");
        var csv = sheet.ToCsv();
        Assert.Equal("Item,\"Note, with comma\"\n\"He said \"\"hi\"\"\",\"two\nlines\"\n,,\" padded \"\n\"=SUM(A1,B1)\"", csv);
        var back = Sheet.Parse(csv);
        for (var r = 0; r < 4; r++)
            for (var c = 0; c < 3; c++)
                Assert.Equal(sheet.Input(r, c), back.Input(r, c));
        Assert.Equal(csv, back.ToCsv());
        Assert.Equal(0, Sheet.Parse("").RowCount);
        Assert.Equal("a,b", Sheet.Parse("a,b\r\n\r\n").ToCsv());
    }

    [Fact]
    public void AddressesRoundTrip()
    {
        foreach (var (text, row, column) in new[] { ("A1", 0, 0), ("Z9", 8, 25), ("AA10", 9, 26), ("CV1000", 999, 99), ("$B$2", 1, 1) })
        {
            Assert.True(Sheet.TryAddress(text, out var r, out var c));
            Assert.Equal((row, column), (r, c));
            Assert.Equal(text.Replace("$", ""), Sheet.Address(r, c));
        }
        Assert.False(Sheet.TryAddress("A0", out _, out _));
        Assert.False(Sheet.TryAddress("1A", out _, out _));
    }

    [Fact]
    public void SheetBlocksAreFoundAndRewrittenInPlace()
    {
        var markdown = "---\nid: 0b8f0c1e-1d33-4e8a-9a55-6c1f3d2b7a10\n```sheet\nnot: a block\n---\n# Budget\n\nIntro.\n\n```sheet header\nItem,Cost\nRent,1200\n```\n\n```js\n```sheet\n```\n\n~~~~sheet\na\n~~~~\n\nEnd.\n";
        var blocks = SheetBlocks.Find(markdown);
        Assert.Equal(2, blocks.Count);
        Assert.True(blocks[0].Header);
        Assert.Equal("Item,Cost\nRent,1200", blocks[0].Csv);
        Assert.Equal("```sheet header\nItem,Cost\nRent,1200\n```", markdown[blocks[0].Start..blocks[0].End]);
        Assert.False(blocks[1].Header);
        Assert.Equal("a", blocks[1].Csv);

        var sheet = Sheet.Parse(blocks[0].Csv);
        sheet.Set(2, 0, "Total");
        sheet.Set(2, 1, "=SUM(B2:B2)");
        var updated = SheetBlocks.Replace(markdown, blocks[0], sheet.ToCsv());
        Assert.Contains("```sheet header\nItem,Cost\nRent,1200\nTotal,=SUM(B2:B2)\n```\n\n```js", updated);
        Assert.Equal(1200, Sheet.Parse(SheetBlocks.Find(updated)[0].Csv).Evaluate()[2][1].Number);
        Assert.EndsWith("~~~~sheet\na\n~~~~\n\nEnd.\n", updated);

        // A cell whose text starts a line with backticks gets a longer fence, so the block still closes where it should.
        var fenced = SheetBlocks.Render("\"x\n```\"", false);
        Assert.StartsWith("````sheet\n", fenced);
        Assert.Equal("\"x\n```\"", SheetBlocks.Find("# T\n\n" + fenced + "\n")[0].Csv);
    }

    [Fact]
    public void OnlySheetBlocksTheWebShowsAreFound()
    {
        // The web app shows a sheet only for a fence at the start of its line and outside an HTML comment, so MCP's
        // block numbers match what the owner sees.
        var markdown = "# T\n\n- item\n\n   ```sheet\n   1\n   ```\n\n<!--\n```sheet\n2\n```\n-->\n\n<!-- one line -->\n\n```sheet\n3\n```\n";
        var blocks = SheetBlocks.Find(markdown);
        Assert.Single(blocks);
        Assert.Equal("3", blocks[0].Csv);
    }

    [Fact]
    public void OneFormulaIsBoundedTheSameWayAsTheWebsEvaluator()
    {
        static string Value(string formula)
        {
            var sheet = new Sheet();
            sheet.Set(0, 0, formula);
            return sheet.Evaluate()[0][0].Display;
        }
        Assert.Equal("1", Value("=" + new string('(', 99) + "1" + new string(')', 99)));
        Assert.Equal("#ERROR!", Value("=" + new string('(', 100) + "1" + new string(')', 100)));
        Assert.Equal("#ERROR!", Value("=" + new string('(', 200000) + "1" + new string(')', 200000)));
        Assert.Equal("1001", Value("=" + string.Concat(Enumerable.Repeat("1+", 1000)) + "1"));
        Assert.Equal("#ERROR!", Value("=" + string.Concat(Enumerable.Repeat("1+", 4000)) + "1"));
        Assert.Equal("#ERROR!", Value("=" + string.Concat(Enumerable.Repeat("1+", 5000)) + "1"));
    }

    [Fact]
    public void TheGridIsBounded()
    {
        var sheet = new Sheet();
        Assert.Throws<ArgumentOutOfRangeException>(() => sheet.Set(Sheet.MaxRows, 0, "x"));
        Assert.Throws<ArgumentOutOfRangeException>(() => sheet.Set(0, Sheet.MaxColumns, "x"));
        Assert.Throws<InvalidDataException>(() => Sheet.Parse(string.Join(',', Enumerable.Repeat("x", Sheet.MaxColumns + 1))));
        // A long chain of references, each cell waiting on the one below, evaluates without overflowing, even when the
        // caller's thread has little stack (Windows gives a thread 1 MB; this one has a quarter of that).
        for (var r = 0; r < Sheet.MaxRows; r++) sheet.Set(r, 0, r == Sheet.MaxRows - 1 ? "1" : $"=A{r + 2}+1");
        double? top = null;
        var caller = new Thread(() => top = sheet.Evaluate()[0][0].Number, 256 * 1024);
        caller.Start();
        caller.Join();
        Assert.Equal(Sheet.MaxRows, top);
    }
}

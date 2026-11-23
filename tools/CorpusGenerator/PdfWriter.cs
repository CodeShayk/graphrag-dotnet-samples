using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace CorpusGenerator;

// Lays out a source file on A4 pages with Helvetica, in the content-stream order a Word export produces:
// repeated header and footer lines on every page, headings in larger type, two-column clause text whose
// lines alternate between the columns in stored order, and tables whose rows continue across page breaks.
internal static class PdfWriter
{
    private const double Left = 60, Right = 535, Top = 760, Bottom = 80, Line = 14;
    private const double ColumnGap = 25;

    private sealed record Op(string Text, double Size, double X, double Y, bool Bold);

    public static void Write(string[] lines, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var headers = lines.Where(l => l.StartsWith("@header", StringComparison.Ordinal))
            .Select(l => l[(l.IndexOf(' ') + 1)..].Trim()).ToList();

        var pages = new List<List<Op>> { new() };
        var y = Top;
        string[]? tableHeader = null;
        List<string>? columnParagraphs = null;

        void NewPage()
        {
            pages.Add([]);
            y = Top;
            if (tableHeader is not null) EmitRow(tableHeader, bold: true);
        }

        void Emit(string text, double size, double x, bool bold = false)
        {
            if (y < Bottom) NewPage();
            pages[^1].Add(new Op(text, size, x, y, bold));
        }

        void EmitRow(string[] cells, bool bold)
        {
            var left = Wrap(cells[0], 38);
            var right = Wrap(cells.Length > 1 ? cells[1] : "", 48);
            if (y - Line * Math.Max(left.Count, right.Count) < Bottom) NewPage();
            for (var i = 0; i < Math.Max(left.Count, right.Count); i++)
            {
                if (i < left.Count) pages[^1].Add(new Op(left[i], 10, Left, y, bold));
                if (i < right.Count) pages[^1].Add(new Op(right[i], 10, Left + 200, y, bold));
                y -= Line;
            }
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("@header", StringComparison.Ordinal)) continue;

            if (line == "@columns") { columnParagraphs = []; continue; }
            if (line == "@endcolumns")
            {
                EmitColumns(columnParagraphs!, pages, ref y);
                columnParagraphs = null;
                continue;
            }
            if (columnParagraphs is not null) { if (line.Length > 0) columnParagraphs.Add(line); continue; }

            if (line == "@pagebreak") { NewPage(); continue; }

            if (line.StartsWith('|'))
            {
                var cells = line.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
                if (tableHeader is null)
                {
                    tableHeader = cells;
                    EmitRow(cells, bold: true);
                }
                else
                {
                    EmitRow(cells, bold: false);
                }
                continue;
            }
            if (tableHeader is not null) { tableHeader = null; y -= Line / 2; }
            if (line.Length == 0) continue;

            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                y -= Line / 2;
                Emit(line[3..], 13, Left, bold: true);
                y -= Line + 4;
            }
            else if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                Emit(line[2..], 16, Left, bold: true);
                y -= Line + 8;
            }
            else
            {
                foreach (var wrapped in Wrap(line, 92))
                {
                    Emit(wrapped, 10, Left);
                    y -= Line;
                }
                y -= 4;
            }
        }

        var builder = new PdfDocumentBuilder();
        var regular = builder.AddStandard14Font(Standard14Font.Helvetica);
        var bold = builder.AddStandard14Font(Standard14Font.HelveticaBold);
        builder.DocumentInformation.Title = headers.FirstOrDefault() ?? Path.GetFileNameWithoutExtension(path);

        for (var p = 0; p < pages.Count; p++)
        {
            var page = builder.AddPage(PageSize.A4);
            var headerY = 815.0;
            foreach (var header in headers)
            {
                page.AddText(header, 8, new PdfPoint(Left, headerY), regular);
                headerY -= 11;
            }
            foreach (var op in pages[p])
                page.AddText(op.Text, op.Size, new PdfPoint(op.X, op.Y), op.Bold ? bold : regular);
            page.AddText($"Page {p + 1} of {pages.Count}", 8, new PdfPoint(Right - 50, 40), regular);
        }

        File.WriteAllBytes(path, builder.Build());
    }

    // Two text columns. Lines are written left, right, left, right ... so the stored order interleaves the columns.
    private static void EmitColumns(List<string> paragraphs, List<List<Op>> pages, ref double y)
    {
        var width = (Right - Left - ColumnGap) / 2;
        var all = new List<List<string>>();
        foreach (var paragraph in paragraphs) all.Add(Wrap(paragraph, 44));

        var total = all.Sum(p => p.Count + 1);
        var left = new List<string>();
        var right = new List<string>();
        foreach (var paragraph in all)
        {
            var target = left.Count < total / 2 ? left : right;
            target.AddRange(paragraph);
            target.Add("");
        }

        for (var i = 0; i < Math.Max(left.Count, right.Count); i++)
        {
            if (i < left.Count && left[i].Length > 0) pages[^1].Add(new Op(left[i], 10, Left, y, false));
            if (i < right.Count && right[i].Length > 0) pages[^1].Add(new Op(right[i], 10, Left + width + ColumnGap, y, false));
            y -= Line;
        }
        y -= 6;
    }

    private static List<string> Wrap(string text, int maxChars)
    {
        var lines = new List<string>();
        var current = "";
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current.Length > 0 && current.Length + 1 + word.Length > maxChars)
            {
                lines.Add(current);
                current = word;
            }
            else
            {
                current = current.Length == 0 ? word : current + " " + word;
            }
        }
        if (current.Length > 0 || lines.Count == 0) lines.Add(current);
        return lines;
    }
}

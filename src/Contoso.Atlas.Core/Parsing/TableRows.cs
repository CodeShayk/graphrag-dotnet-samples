using Markdig.Extensions.Tables;
using Markdig.Syntax;

namespace Contoso.Atlas.Core.Parsing;

/// <summary>
/// The shared header=value row format: "row: Service=RefundWorker; Dependency=Fabrikam Payments; Type=direct".
/// Word tables (Listing 5.6), Markdown pipe tables, HTML tables and rebuilt PDF tables all come out this way.
/// </summary>
public static class TableRows
{
    public const string RowPrefix = "row: ";

    /// <summary>Serializes a grid whose first row is the header; one line per later row.</summary>
    public static string Serialize(IReadOnlyList<IReadOnlyList<string>> rows, List<ParseWarning>? warnings = null, string code = "table.ragged")
    {
        if (rows.Count < 2) return string.Join(" | ", rows.SelectMany(r => r));

        var header = rows[0];
        var lines = new List<string>(rows.Count - 1);
        foreach (var row in rows.Skip(1))
        {
            if (row.Count != header.Count)
                warnings?.Add(new(code, $"{row.Count} cells under {header.Count} headers"));
            lines.Add(Row(header, row));
        }
        return string.Join('\n', lines);
    }

    public static string Row(IReadOnlyList<string> header, IReadOnlyList<string> values) =>
        RowPrefix + string.Join("; ", header.Zip(values, (h, v) => $"{h}={v}"));

    public static string FromMarkdig(Table table)
    {
        var rows = new List<IReadOnlyList<string>>();
        foreach (var row in table.OfType<TableRow>())
        {
            rows.Add([.. row.OfType<TableCell>().Select(cell => string.Join(' ',
                cell.OfType<ParagraphBlock>().Select(p => MarkdownParser.InlineText(p.Inline).Trim())).Trim())]);
        }
        return Serialize(rows);
    }
}

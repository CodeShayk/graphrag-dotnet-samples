using System.Text.Json;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Parsing;

namespace Contoso.Atlas.Labs.Chapter06;

public sealed record TypeSummary(string Type, int Documents, int Units, double MeanFill, int OverBudget, int OverlapTokens);

/// <summary>One runbook dependency table and where its rows landed.</summary>
public sealed record DependencyTableCheck(string DocumentId, int Rows, IReadOnlyList<string> UnitIds, int CutRows)
{
    public bool Whole => UnitIds.Count == 1 && CutRows == 0;
}

/// <summary>The chunk command: unit counts per document type, mean fill, units over budget, projected calls, table check.</summary>
public static class ChunkLab
{
    /// <summary>Runbook ids whose dependency tables carry Tomás's Fabrikam question (Q1).</summary>
    public static readonly string[] Q1Tables = ["DOC-RB-refund-worker", "DOC-RB-carrier-portal"];

    public static IReadOnlyList<TypeSummary> Summarize(IReadOnlyList<TextUnit> units, int size) =>
        [.. units.GroupBy(u => LabCorpus.TypeOf(u.DocumentId))
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new TypeSummary(g.Key, g.Select(u => u.DocumentId).Distinct().Count(), g.Count(),
                g.Average(u => (double)u.TokenCount / size), g.Count(u => u.TokenCount > size), g.Sum(u => u.OverlapTokens)))];

    /// <summary>
    /// Every table with a Dependency= column in a runbook must land whole in one unit, and no unit may hold a cut row:
    /// each "row:" line in a runbook unit must be a complete row of one of that runbook's tables.
    /// </summary>
    public static IReadOnlyList<DependencyTableCheck> CheckDependencyTables(
        IReadOnlyList<Document> documents, IReadOnlyList<TextUnit> units)
    {
        var checks = new List<DependencyTableCheck>();
        foreach (var document in documents.Where(d => LabCorpus.TypeOf(d.Id) == "Runbook"))
        {
            var documentUnits = units.Where(u => u.DocumentId == document.Id).ToList();
            var tables = document.Sections.SelectMany(s => s.Blocks).Where(b => b.Kind == BlockKind.Table).ToList();
            var allRows = tables.SelectMany(t => t.Text.Split('\n')).ToHashSet(StringComparer.Ordinal);
            var cut = documentUnits.SelectMany(u => u.Text.Split('\n'))
                .Count(line => line.StartsWith(TableRows.RowPrefix, StringComparison.Ordinal) && !allRows.Contains(line));

            foreach (var table in tables.Where(t => t.Text.Contains("Dependency=", StringComparison.Ordinal)))
            {
                var rows = table.Text.Split('\n');
                var holding = documentUnits
                    .Where(u => rows.Any(r => u.Text.Split('\n').Contains(r, StringComparer.Ordinal)))
                    .Select(u => u.Id).ToList();
                var missing = rows.Count(r => !documentUnits.Any(u => u.Text.Split('\n').Contains(r, StringComparer.Ordinal)));
                checks.Add(new DependencyTableCheck(document.Id, rows.Length, holding, cut + missing));
            }
        }
        return checks;
    }

    public static async Task<int> RunAsync(string corpus, int size, int overlap, StructureAwareChunker chunker, CancellationToken ct)
    {
        var (run, units) = await LabUnits.ChunkCorpusAsync(corpus, chunker, ct);
        var setup = $"{run.Report.Corpus} ({run.Report.Distinct} distinct documents of {run.Report.FilesRead}; a sample of the 312-document corpus) · " +
                    $"{StructureAwareChunker.Version} · size {size} / overlap {overlap} · o200k (tiktoken) counts · {DateTimeOffset.Now:yyyy-MM-dd}";
        Console.WriteLine(setup);
        Console.WriteLine();

        Console.WriteLine($"{"Type",-13} {"Docs",4} {"Units",5} {"Mean fill",9} {"Over budget",11} {"Overlap tokens",14}");
        foreach (var t in Summarize(units, size))
            Console.WriteLine($"{t.Type,-13} {t.Documents,4} {t.Units,5} {t.MeanFill,9:P0} {t.OverBudget,11} {t.OverlapTokens,14}");
        var over = units.Where(u => u.TokenCount > size).ToList();
        Console.WriteLine($"{"Total",-13} {run.Distinct.Count,4} {units.Count,5} {units.Average(u => (double)u.TokenCount / size),9:P0} {over.Count,11} {units.Sum(u => u.OverlapTokens),14}");
        foreach (var unit in over)
            Console.WriteLine($"  over budget: {unit.Id} {unit.DocumentId} #{unit.ChunkIndex} {unit.TokenCount} tokens");

        Console.WriteLine();
        Console.WriteLine($"Projected extraction calls, first pass plus one gleaning (2n): {2 * units.Count} for {units.Count} units.");
        Console.WriteLine("Corrections, splits and claims calls come on top (Chapter 7).");

        Console.WriteLine();
        var checks = CheckDependencyTables(run.Distinct, units);
        Console.WriteLine($"Dependency tables in runbooks: {checks.Count}, whole in one unit: {checks.Count(c => c.Whole)}");
        foreach (var check in checks.Where(c => !c.Whole || Q1Tables.Contains(c.DocumentId)))
        {
            var label = check.Whole ? "whole" : "FAILED";
            var q1 = Q1Tables.Contains(check.DocumentId) ? " (Q1)" : "";
            Console.WriteLine($"  {label,-6} {check.DocumentId}{q1}: {check.Rows} rows in unit(s) {string.Join(", ", check.UnitIds)}" +
                              (check.CutRows > 0 ? $", {check.CutRows} cut or missing rows" : ""));
        }

        var path = Path.Combine(LabPaths.CapturesDirectory, $"units-{size}-{overlap}.jsonl");
        await File.WriteAllLinesAsync(path,
            [JsonSerializer.Serialize(new { setup }, LabCorpus.JsonLines), .. units.Select(u => JsonSerializer.Serialize(u, LabCorpus.JsonLines))], ct);
        Console.WriteLine();
        Console.WriteLine($"Units: {Path.GetRelativePath(LabPaths.RepositoryRoot, path).Replace('\\', '/')}");

        if (checks.All(c => c.Whole)) return 0;
        Console.Error.WriteLine("Table check failed: a dependency table spans more than one unit or a row was cut.");
        return 1;
    }
}

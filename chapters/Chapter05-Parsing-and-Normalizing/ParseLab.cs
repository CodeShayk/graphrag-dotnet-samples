using System.Text.Json;
using Contoso.Atlas.Core.Parsing;

namespace Contoso.Atlas.Labs.Chapter05;

/// <summary>The parse command and the report writer.</summary>
public static class ParseLab
{
    public const string ReportFile = "parse-report.json";

    public static async Task<int> RunAsync(string corpus, bool writeReport, CancellationToken ct)
    {
        var run = await new CorpusParser().ParseAsync(corpus, ct);
        var report = run.Report;
        Print(run);

        if (writeReport)
        {
            var path = Path.Combine(LabPaths.CapturesDirectory, ReportFile);
            await File.WriteAllTextAsync(path, ToJson(report, Setup(report)), ct);
            Console.WriteLine($"Report: {Path.GetRelativePath(LabPaths.RepositoryRoot, path).Replace('\\', '/')}");
        }

        if (!report.Reconciled)
        {
            Console.Error.WriteLine($"Totals don't reconcile: {report.Parsed} parsed + {report.Failed} failed != {report.FilesRead} files read.");
            return 1;
        }
        return report.Failed == 0 ? 0 : 1;
    }

    public static string Setup(ParseReport report) =>
        $"{report.Corpus} ({report.FilesRead} files; a sample of the 312-document corpus) · normalizer {DocumentBuilder.NormalizerVersion} · " +
        $"shingles 5 words, threshold 0.8 · {DateTimeOffset.Now:yyyy-MM-dd} · {Environment.MachineName}";

    /// <summary>The JSON report: the setup line first, then the report itself.</summary>
    public static string ToJson(ParseReport report, string setup) =>
        JsonSerializer.Serialize(new { setup, report }, LabCorpus.Json);

    private static void Print(CorpusParseRun run)
    {
        var report = run.Report;
        Console.WriteLine(Setup(report));
        Console.WriteLine();
        Console.WriteLine($"{"Format",-11} {"Files",5} {"Parsed",6} {"Failed",6}");
        foreach (var (format, totals) in report.ByFormat)
            Console.WriteLine($"{format,-11} {totals.Files,5} {totals.Parsed,6} {totals.Failed,6}");
        Console.WriteLine($"{"Total",-11} {report.FilesRead,5} {report.Parsed,6} {report.Failed,6}");
        Console.WriteLine();
        Console.WriteLine(report.Reconciled
            ? $"Reconciled: {report.Parsed} parsed + {report.Failed} failed = {report.FilesRead} files read. " +
              "(This sample has 52 documents; the book's 312 is the full corpus.)"
            : $"NOT reconciled: {report.Parsed} parsed + {report.Failed} failed != {report.FilesRead} files read.");
        foreach (var failure in report.Failures)
            Console.WriteLine($"  failed: {failure.SourcePath}: {failure.Error}");

        var restricted = report.Documents.Where(d => d.AclGroup == DocumentBuilder.Restricted).Select(d => d.Id).ToList();
        Console.WriteLine($"{DocumentBuilder.Restricted} ({restricted.Count}): {string.Join(", ", restricted)}");

        var warnings = report.Documents.SelectMany(d => d.Warnings.Select(w => (d.Id, Warning: w))).ToList();
        Console.WriteLine("Warnings by code:" + (warnings.Count == 0 ? " none" : ""));
        foreach (var group in warnings.GroupBy(w => w.Warning.Code).OrderBy(g => g.Key, StringComparer.Ordinal))
            Console.WriteLine($"  {group.Key,-26} {group.Count(),3}  {string.Join(", ", group.Select(w => w.Id).Distinct())}");

        var hidden = warnings.Where(w => w.Warning.Code == "html.hidden-text").ToList();
        Console.WriteLine("Hidden-text findings:" + (hidden.Count == 0 ? " none" : ""));
        foreach (var (id, warning) in hidden)
            Console.WriteLine($"  {id}: {warning.Detail} at {warning.Location}");

        Console.WriteLine("Duplicates (marked duplicateOf, skipped by later stages):" + (report.Duplicates.Count == 0 ? " none" : ""));
        foreach (var pair in report.Duplicates)
            Console.WriteLine($"  {pair.Duplicate} duplicates {pair.Canonical} ({pair.Code}, Jaccard {pair.Jaccard:F2})");
        Console.WriteLine("Pairs between 0.5 and 0.8:" + (report.NearMisses.Count == 0 ? " none" : ""));
        foreach (var pair in report.NearMisses)
            Console.WriteLine($"  {pair.Canonical} ~ {pair.Duplicate} (Jaccard {pair.Jaccard:F2})");

        var missing = report.Documents.Where(d => d.SourceDate is null).Select(d => d.Id).ToList();
        Console.WriteLine($"date.missing: {(missing.Count == 0 ? "none" : string.Join(", ", missing))}");
        Console.WriteLine($"Distinct documents for chunking: {report.Distinct}");
    }
}

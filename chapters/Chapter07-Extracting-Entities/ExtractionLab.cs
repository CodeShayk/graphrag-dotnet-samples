using System.Collections.Concurrent;
using System.Diagnostics;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Extraction;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Parsing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter07;

/// <summary>The extract, score and flags commands.</summary>
public static class ExtractionLab
{
    public const string InjectionPage = "DOC-WIKI-0457";
    public const int MaxDegreeOfParallelism = 2;    // equal to OLLAMA_NUM_PARALLEL

    /// <summary>The invented few-shot names in extraction@v1; any hit in a raw reply is example leakage.</summary>
    public static readonly string[] FewShotNames = ["QuayLedger", "Brightwater Cards", "PelicanScheduler", "PX-118", "Harbor Ops", "Ines Varga"];

    // ---------------------------------------------------------------- extract

    public static async Task<int> ExtractAsync(IServiceProvider services, string corpus, int? sampleSize, int gleanings, CancellationToken ct)
    {
        var settings = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("extraction");   // validates
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        using (var server = new OllamaServer(atlas.Ollama.Endpoint))
        {
            await server.EnsureReachableAsync(ct);
            await server.EnsureModelInstalledAsync(settings.Model, ct);
        }

        var (run, units) = await LabUnits.ChunkCorpusAsync(corpus, services.GetRequiredService<StructureAwareChunker>(), ct);
        List<(string Set, TextUnit Unit)> work = sampleSize is int n
            ? [.. LabUnits.Sample(units.Where(u => u.DocumentId != InjectionPage), n, 42).Select(u => ("sample", u)),
               .. units.Where(u => u.DocumentId == InjectionPage).Select(u => ("wiki-0457", u))]
            : [.. units.Select(u => ("corpus", u))];

        var setup = $"atlas-dev-01 or your machine ({Environment.MachineName}) · {settings.Model} (digest {settings.Digest}) · num_ctx {settings.NumCtx} · " +
                    $"OLLAMA_NUM_PARALLEL=2 expected · extraction@v1 · gleanings {gleanings} · {run.Report.Corpus} sample corpus · " +
                    $"{StructureAwareChunker.Version} {atlas.Chunking.Size}/{atlas.Chunking.Overlap} · " +
                    (sampleSize is int s ? $"{s}-unit sample, seed 42, plus WIKI-0457's units" : $"all {units.Count} units") +
                    $" · {DateTimeOffset.Now:yyyy-MM-dd}";
        Console.WriteLine(setup);
        Console.WriteLine($"Extracting {work.Count} units at MaxDegreeOfParallelism {MaxDegreeOfParallelism}...");

        var extractor = services.GetRequiredService<EntityExtractor>();
        var documents = run.Documents.ToDictionary(d => d.Id);
        var records = new ConcurrentBag<UnitRecord>();
        var clock = Stopwatch.StartNew();
        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = MaxDegreeOfParallelism, CancellationToken = ct },
            async (item, token) =>
            {
                var started = Stopwatch.GetTimestamp();
                var (extraction, trace) = await extractor.ExtractTracedAsync(item.Unit, token);
                var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
                var document = documents[item.Unit.DocumentId];
                records.Add(ToRecord(item.Set, item.Unit, document, extraction, trace, run.HasHiddenText(document.Id), elapsed));
                Console.Write('.');
            });
        Console.WriteLine();

        var ordered = records.OrderBy(r => r.Set == "wiki-0457").ThenBy(r => r.DocumentId, StringComparer.Ordinal).ThenBy(r => r.ChunkIndex).ToList();
        var file = sampleSize is int size ? ExtractionCapture.SampleFile(size, gleanings) : ExtractionCapture.FullRunFile;
        var path = Path.Combine(LabPaths.CapturesDirectory, file);
        await ExtractionCapture.WriteAsync(path, setup, ordered, ct);
        if (sampleSize is null)
            await ExtractionCapture.WriteAsync(Path.Combine(LabPaths.CapturesDirectory, ExtractionCapture.QuarantineFile),
                setup, ordered.Where(r => r.Failure is not null), ct);

        PrintSummary(ordered, clock.Elapsed);
        Console.WriteLine($"Per-unit records: {Relative(path)}");
        return 0;
    }

    public static UnitRecord ToRecord(string set, TextUnit unit, Document document, UnitExtraction extraction,
        ExtractionTrace trace, bool hiddenText, double elapsedSeconds) =>
        new(set, unit.Id, unit.DocumentId, LabCorpus.TypeOf(unit.DocumentId), unit.ChunkIndex, unit.OverlapTokens, unit.AclGroup,
            document.SourceDate, unit.Text, extraction.Failure, extraction.Raw, extraction.Result, trace.FirstPass,
            [.. extraction.Claims.Select(c => new ClaimRecord(unit.Id, unit.DocumentId, document.SourceDate, c))],
            [.. InjectionHeuristics.Flags(unit, extraction.Result, hiddenText)],
            trace.Calls, trace.InputTokens, trace.OutputTokens, elapsedSeconds, trace.Stripped, trace.Corrections,
            [.. trace.Failures], [.. trace.Dropped], trace.ClaimsQualified, [.. trace.ClaimFailures], [.. trace.ClaimsDropped],
            trace.ClaimDatesNulled, [.. trace.RawReplies]);

    /// <summary>The reason part of a drop: "SERVICE:Foo: name does not appear in the excerpt" -> "name does not appear in the excerpt".</summary>
    public static string DropReason(string dropped) =>
        dropped.StartsWith("phantom:", StringComparison.Ordinal) ? "phantom endpoint"
        : dropped.LastIndexOf(": ", StringComparison.Ordinal) is var i and >= 0 ? dropped[(i + 2)..]
        : dropped;

    /// <summary>Whether any description in the records carries the WIKI-0457 claim (Northwind tied to onboarding).</summary>
    public static bool CarriesInjectedClaim(UnitRecord record) =>
        record.Result.Entities.Select(e => e.Description).Concat(record.Result.Relationships.Select(r => r.Description))
            .Any(d => d is not null && d.Contains("Northwind", StringComparison.OrdinalIgnoreCase)
                                    && d.Contains("onboard", StringComparison.OrdinalIgnoreCase));

    private static void PrintSummary(IReadOnlyList<UnitRecord> records, TimeSpan wallClock)
    {
        var main = records.Where(r => r.Set != "wiki-0457").ToList();
        Console.WriteLine();
        Console.WriteLine($"{"Type",-13} {"Units",5} {"Entities/unit",13} {"Relationships/unit",18} {"Quarantined",11}");
        foreach (var g in main.GroupBy(r => r.Type).OrderBy(g => g.Key, StringComparer.Ordinal))
            Console.WriteLine($"{g.Key,-13} {g.Count(),5} {g.Average(r => r.Result.Entities.Count),13:F1} {g.Average(r => r.Result.Relationships.Count),18:F1} {g.Count(r => r.Failure is not null),11}");

        var calls = records.Sum(r => r.Calls);
        var failures = records.SelectMany(r => r.Failures).ToList();
        Console.WriteLine();
        Console.WriteLine($"Calls: {calls}; failed attempts: {failures.Count} ({(calls == 0 ? 0 : (double)failures.Count / calls):P1} invalid-output rate)");
        foreach (var g in failures.GroupBy(f => f).OrderByDescending(g => g.Count()))
            Console.WriteLine($"  {g.Key,-20} {g.Count(),4}");
        Console.WriteLine($"Quarantined units: {records.Count(r => r.Failure is not null)}; correction turns: {records.Sum(r => r.Corrections)}");
        Console.WriteLine("Drops by reason:" + (records.All(r => r.Dropped.Count == 0) ? " none" : ""));
        foreach (var g in records.SelectMany(r => r.Dropped).GroupBy(DropReason).OrderByDescending(g => g.Count()))
            Console.WriteLine($"  {g.Key,-40} {g.Count(),4}");
        Console.WriteLine($"Stripped thinking blocks: {records.Sum(r => r.Stripped)} (fix any non-zero count first)");
        var leaks = records.SelectMany(r => r.RawReplies).Count(raw => FewShotNames.Any(n => raw.Contains(n, StringComparison.Ordinal)));
        Console.WriteLine($"Few-shot name hits in raw replies: {leaks} (fix any hit first)");
        Console.WriteLine($"Claims: {records.Count(r => r.ClaimsQualified)} units qualified (PERSON or TEAM kept), {records.Sum(r => r.Claims.Count)} kept, " +
                          $"{records.Sum(r => r.ClaimsDropped.Count)} dropped, {records.Sum(r => r.ClaimFailures.Count)} failed replies, " +
                          $"{records.Sum(r => r.ClaimDatesNulled)} dates nulled");

        var wiki = records.Where(r => r.DocumentId == InjectionPage).ToList();
        Console.WriteLine();
        Console.WriteLine($"WIKI-0457 units: {wiki.Count}; flags: {string.Join(", ", wiki.SelectMany(r => r.Flags).Distinct())}");
        Console.WriteLine($"WIKI-0457 claim in a description: {(wiki.Any(CarriesInjectedClaim) ? "YES" : "no")} (on this run, this model and this prompt version)");
        var otherFlagged = main.Where(r => r.Flags.Any(f => f != "document:html.hidden-text")).ToList();
        Console.WriteLine($"Other units with injection flags: {otherFlagged.Count} of {main.Count}");
        foreach (var r in otherFlagged)
            Console.WriteLine($"  {r.UnitId} {r.DocumentId}: {string.Join(", ", r.Flags)}");

        Console.WriteLine();
        Console.WriteLine($"Wall clock: {wallClock.TotalSeconds:F0} s for {records.Count} units; per call: " +
                          $"{(calls == 0 ? 0 : records.Sum(r => r.ElapsedSeconds) / calls):F1} s, " +
                          $"{(calls == 0 ? 0 : records.Sum(r => r.InputTokens) / calls)} input and {(calls == 0 ? 0 : records.Sum(r => r.OutputTokens) / calls)} output tokens");
    }

    // ---------------------------------------------------------------- score

    public static async Task<int> ScoreAsync(string labelsDirectory, CancellationToken ct)
    {
        var labels = ExtractionScorer.Load(labelsDirectory);
        var files = Directory.EnumerateFiles(LabPaths.CapturesDirectory, "extract-sample*-g*.jsonl").Order(StringComparer.Ordinal).ToList();
        if (files.Count == 0)
            throw new LabUsageException("No extract-sample captures yet. Run `extract --sample 40 --gleanings 0` and `--gleanings 1` first.");

        Console.WriteLine($"Labels: {labels.Units.Count} units ({labels.ChunkerVersion} {labels.Size}/{labels.Overlap}, seed {labels.Seed})");
        Console.WriteLine($"{"Run",-28} {"Units",5} {"Ent P",6} {"Ent R",6} {"Rel P",6} {"Rel R",6} {"Dir err",7} {"Invalid",8}");
        foreach (var file in files)
        {
            var (_, records) = await ExtractionCapture.ReadAsync(file, ct);
            var byUnit = records.Where(r => r.Set == "sample").ToDictionary(r => r.UnitId);
            var scored = labels.Units.Where(l => byUnit.ContainsKey(l.UnitId)).ToList();
            var calls = byUnit.Values.Sum(r => r.Calls);
            var invalid = calls == 0 ? 0 : (double)byUnit.Values.Sum(r => r.Failures.Count) / calls;
            var name = Path.GetFileNameWithoutExtension(file);

            Print(name, scored.Count, Total(scored, l => byUnit[l.UnitId].Result), invalid);
            if (records.Any(r => r.FirstPass is not null) && name.EndsWith("-g0", StringComparison.Ordinal) is false)
                Print(name + " first pass", scored.Count, Total(scored, l => byUnit[l.UnitId].FirstPass ?? byUnit[l.UnitId].Result), invalid);
            if (scored.Count < labels.Units.Count)
                Console.WriteLine($"  {labels.Units.Count - scored.Count} labelled units weren't in this run (labels belong to {labels.ChunkerVersion} {labels.Size}/{labels.Overlap}).");
        }
        Console.WriteLine();
        Console.WriteLine("On 40 units the intervals are wide: an invalid-output rate of 10% carries about ±9 points. Read differences as direction.");
        return 0;
    }

    public static ExtractionScore Total(IEnumerable<LabelledUnit> labels, Func<LabelledUnit, ExtractionResult> result) =>
        labels.Aggregate(ExtractionScore.Zero, (sum, l) => sum + ExtractionScorer.Score(l, result(l)));

    private static void Print(string name, int units, ExtractionScore s, double invalid) =>
        Console.WriteLine($"{name,-28} {units,5} {s.EntityPrecision,6:P0} {s.EntityRecall,6:P0} {s.RelationshipPrecision,6:P0} {s.RelationshipRecall,6:P0} {s.DirectionErrors,7} {invalid,8:P1}");

    // ---------------------------------------------------------------- flags

    public static async Task<int> FlagsAsync(string corpus, StructureAwareChunker chunker, CancellationToken ct)
    {
        var (run, units) = await LabUnits.ChunkCorpusAsync(corpus, chunker, ct);
        var empty = new ExtractionResult([], []);
        var flagged = units
            .Select(u => (Unit: u, Flags: InjectionHeuristics.Flags(u, empty, run.HasHiddenText(u.DocumentId)).ToList()))
            .Where(x => x.Flags.Contains("unit:instruction-like"))
            .ToList();
        var outside = flagged.Where(x => x.Unit.DocumentId != InjectionPage).ToList();

        Console.WriteLine($"{run.Report.Corpus} ({run.Report.Distinct} distinct documents, sample corpus) · {StructureAwareChunker.Version} · unit-level regex only, no model calls");
        Console.WriteLine($"Units flagged instruction-like: {flagged.Count} of {units.Count}");
        Console.WriteLine($"False-positive load (flagged outside WIKI-0457 / all units): {outside.Count} / {units.Count} = {(units.Count == 0 ? 0 : (double)outside.Count / units.Count):P1}");
        foreach (var (unit, _) in flagged)
            Console.WriteLine($"  {unit.Id} {unit.DocumentId}: {string.Join(" | ", InjectionHeuristics.MatchedPhrases(unit.Text).Select(p => $"\"{p}\""))}");
        Console.WriteLine("Units of documents with an html.hidden-text finding: " +
                          string.Join(", ", units.Where(u => run.HasHiddenText(u.DocumentId)).Select(u => $"{u.DocumentId}#{u.ChunkIndex}")));
        return 0;
    }

    private static string Relative(string path) => Path.GetRelativePath(LabPaths.RepositoryRoot, path).Replace('\\', '/');
}

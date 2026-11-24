using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Parsing;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>
/// Chapter 5's parser over the whole corpus (duplicate marks need every page), with one output per document keyed by
/// its id, raw-file SHA-256, ACL group and normalizer version. No model calls.
/// </summary>
public sealed class ParseStage(IStageOutputStore outputs) : IIndexStage
{
    public string Name => "parse";

    public string Version => DocumentBuilder.NormalizerVersion;

    public async Task RunAsync(IndexRunContext run, CancellationToken ct)
    {
        var parsed = await new CorpusParser().ParseAsync(run.CorpusPath, ct);
        if (parsed.Failures().Count > 0)
            throw new InvalidOperationException(
                $"{parsed.Report.Failed} file(s) failed to parse: {string.Join("; ", parsed.Report.Failures.Select(f => $"{f.SourcePath}: {f.Error}"))}");

        run.Progress.SetTotal(Name, parsed.Documents.Count);
        foreach (var document in parsed.Documents)
        {
            var raw = StageKeys.Sha256(await File.ReadAllBytesAsync(Path.Combine(run.CorpusPath, document.SourcePath), ct));
            var key = StageKeys.Parse(document.Id, raw, document.AclGroup, Version);
            if (await outputs.HasAsync(Name, key, ct)) { run.Progress.Skipped(Name); continue; }
            await outputs.PutAsync(Name, key, document, ct);
            run.Progress.Completed(Name);
        }
        run.Documents = parsed.Distinct;
    }
}

/// <summary>Chapter 6's chunker, one output per document: its text units, keyed by content hash, ACL group and chunker settings.</summary>
public sealed class ChunkStage(StructureAwareChunker chunker, IStageOutputStore outputs, QuarantineList? quarantine = null) : IIndexStage
{
    public string Name => "chunk";

    public string Version => StructureAwareChunker.Version;

    public async Task RunAsync(IndexRunContext run, CancellationToken ct)
    {
        run.Progress.SetTotal(Name, run.Documents.Count);
        var units = new List<TextUnit>();
        foreach (var document in run.Documents)
        {
            var key = StageKeys.Chunk(document, run.Versions);
            if (await outputs.HasAsync(Name, key, ct) && await outputs.GetAsync<List<TextUnit>>(Name, key, ct) is { } stored)
            {
                units.AddRange(stored);
                run.Progress.Skipped(Name);
                continue;
            }
            var chunked = chunker.Chunk(document);
            await outputs.PutAsync(Name, key, chunked, ct);
            units.AddRange(chunked);
            run.Progress.Completed(Name);
        }
        // Chapter 20: units an earlier run quarantined stay withdrawn.
        var withdrawn = quarantine is null ? new HashSet<string>() : await quarantine.UnitIdsAsync(ct);
        run.Units = withdrawn.Count == 0 ? units : [.. units.Where(u => !withdrawn.Contains(u.Id))];
    }
}

internal static class ParseRunExtensions
{
    public static IReadOnlyList<ParseFailure> Failures(this CorpusParseRun run) => run.Report.Failures;
}

using System.Runtime.CompilerServices;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Extraction;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Resolution;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>What a stage key is built from: the run's versions and its output-shaping settings.</summary>
public sealed record RunKeyInputs(RunVersions Run, IReadOnlyDictionary<string, string> Settings)
{
    /// <summary>The recorded version of a prompt file, such as "extraction@v1" for "extraction".</summary>
    public string Prompt(string name) => Run.Prompts.GetValueOrDefault(name) ?? $"{name}@missing";

    public string Setting(string key) => Settings.GetValueOrDefault(key) ?? "";
}

/// <summary>The completed run an update starts from: its record and the stage keys it recorded.</summary>
public sealed record PreviousRun(IndexRunRecord? Record, IReadOnlyDictionary<string, string> Keys)
{
    public static PreviousRun None { get; } = new(null, new Dictionary<string, string>());

    public string ResolveKey => Keys.GetValueOrDefault("resolve") ?? "";

    public string ClusterKey => Keys.GetValueOrDefault("cluster") ?? "";

    public string? RunId => Record?.RunId;
}

/// <summary>
/// One index run as the stages see it: its id, corpus, versions and progress, and what earlier stages produced
/// (documents, text units, the resolved graph, communities and reports), kept in memory for the stages after them.
/// </summary>
public sealed class IndexRunContext(string runId, string corpusPath, RunKeyInputs versions, StageProgressTracker progress)
{
    public string RunId => runId;

    public string CorpusPath => corpusPath;

    public RunKeyInputs Versions => versions;

    public StageProgressTracker Progress => progress;

    public PreviousRun Previous { get; init; } = PreviousRun.None;

    public RunChanges Changes { get; } = new();

    /// <summary>The stage keys this run used ("resolve", "cluster"), saved as the "run-keys" output for later updates.</summary>
    public Dictionary<string, string> Keys { get; } = new(StringComparer.Ordinal);

    /// <summary>Chapter 20: this run's resolve-stage key (what Listing 20.1 re-resolves against).</summary>
    public string ResolveKey => Keys.GetValueOrDefault("resolve") ?? "";

    /// <summary>Distinct documents (duplicates skipped), set by the parse stage.</summary>
    public IReadOnlyList<Document> Documents { get; set; } = [];

    /// <summary>Every text unit of <see cref="Documents"/>, set by the chunk stage.</summary>
    public IReadOnlyList<TextUnit> Units { get; set; } = [];

    public ResolvedGraph? Graph { get; set; }

    /// <summary>Chapter 7's injection flags per text unit (from its extraction), set by the resolve stage.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> UnitFlags { get; set; } = new Dictionary<string, IReadOnlyList<string>>();

    public IReadOnlyList<GraphCommunity> Communities { get; set; } = [];

    public IReadOnlyList<CommunityReport> Reports { get; set; } = [];

    /// <summary>Saves the run record with the current progress counters; the pipeline sets it.</summary>
    public Func<CancellationToken, Task> FlushAsync { get; set; } = _ => Task.CompletedTask;

    /// <summary>The text units the extract stage reads, in chunk order.</summary>
    public async IAsyncEnumerable<TextUnit> TextUnitsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var unit in Units)
        {
            ct.ThrowIfCancellationRequested();
            yield return unit;
        }
        await Task.CompletedTask;
    }

    public Document DocumentOf(string documentId) =>
        Documents.FirstOrDefault(d => d.Id == documentId)
        ?? throw new InvalidOperationException($"{documentId} isn't among this run's documents.");
}

/// <summary>
/// Thread-safe per-stage counters for the run record. Total, done, skipped and quarantined describe the current
/// attempt; cache hits and misses (from the file cache) and token sums (from <see cref="UsageCounter"/>) accumulate
/// across attempts, so a resumed run's record still shows every miss it paid for.
/// </summary>
public sealed class StageProgressTracker(FileDistributedCache cache, UsageCounter usage,
    IReadOnlyDictionary<string, StageProgress>? earlier = null)
{
    private sealed class Counter
    {
        public int Total, Done, Skipped, Quarantined;
        public long BaseHits, BaseMisses, BaseInput, BaseOutput;      // earlier attempts and finished spans
        public (long Hits, long Misses)? CacheAtStart;
        public (long Calls, long Input, long Output)? UsageAtStart;
    }

    private readonly Dictionary<string, Counter> _stages = Seed(earlier);
    private readonly Lock _gate = new();

    private static Dictionary<string, Counter> Seed(IReadOnlyDictionary<string, StageProgress>? earlier) =>
        (earlier ?? new Dictionary<string, StageProgress>()).ToDictionary(p => p.Key, p => new Counter
        {
            BaseHits = p.Value.CacheHits, BaseMisses = p.Value.CacheMisses,
            BaseInput = p.Value.InputTokens, BaseOutput = p.Value.OutputTokens,
        }, StringComparer.Ordinal);

    /// <summary>Starts a stage for this attempt: resets its item counts and starts measuring cache and token deltas.</summary>
    public void Begin(string stage, int total = 0)
    {
        lock (_gate)
        {
            var c = Get(stage);
            (c.Total, c.Done, c.Skipped, c.Quarantined) = (total, 0, 0, 0);
            c.CacheAtStart = cache.Counts;
            c.UsageAtStart = usage.Totals;
        }
    }

    /// <summary>Stops measuring a stage: its deltas become part of its base.</summary>
    public void End(string stage)
    {
        lock (_gate)
        {
            var c = Get(stage);
            var (hits, misses, input, output) = Live(c);
            (c.BaseHits, c.BaseMisses, c.BaseInput, c.BaseOutput) = (hits, misses, input, output);
            c.CacheAtStart = null;
            c.UsageAtStart = null;
        }
    }

    public void SetTotal(string stage, int total)
    {
        lock (_gate) Get(stage).Total = total;
    }

    public void Skipped(string stage, int count = 1)
    {
        lock (_gate) Get(stage).Skipped += count;
    }

    public void Completed(string stage, int count = 1)
    {
        lock (_gate) Get(stage).Done += count;
    }

    /// <summary>An extraction output: done, and quarantined when validation quarantined the unit.</summary>
    public void Completed(string stage, UnitExtraction result)
    {
        lock (_gate)
        {
            var c = Get(stage);
            c.Done++;
            if (result.IsQuarantined) c.Quarantined++;
        }
    }

    public void Quarantined(string stage, int count = 1)
    {
        lock (_gate) Get(stage).Quarantined += count;
    }

    public StageProgress Of(string stage)
    {
        lock (_gate)
        {
            var c = Get(stage);
            var (hits, misses, input, output) = Live(c);
            return new StageProgress(c.Total, c.Done, c.Skipped, c.Quarantined, hits, misses, input, output);
        }
    }

    public Dictionary<string, StageProgress> Snapshot()
    {
        lock (_gate)
            return _stages.Keys.ToDictionary(k => k, k =>
            {
                var c = _stages[k];
                var (hits, misses, input, output) = Live(c);
                return new StageProgress(c.Total, c.Done, c.Skipped, c.Quarantined, hits, misses, input, output);
            }, StringComparer.Ordinal);
    }

    private (long Hits, long Misses, long Input, long Output) Live(Counter c)
    {
        var (hits, misses) = cache.Counts;
        var (_, input, output) = usage.Totals;
        return (c.BaseHits + (c.CacheAtStart is { } h ? hits - h.Hits : 0),
                c.BaseMisses + (c.CacheAtStart is { } m ? misses - m.Misses : 0),
                c.BaseInput + (c.UsageAtStart is { } u ? input - u.Input : 0),
                c.BaseOutput + (c.UsageAtStart is { } o ? output - o.Output : 0));
    }

    private Counter Get(string stage)
    {
        if (!_stages.TryGetValue(stage, out var c)) _stages[stage] = c = new Counter();
        return c;
    }
}

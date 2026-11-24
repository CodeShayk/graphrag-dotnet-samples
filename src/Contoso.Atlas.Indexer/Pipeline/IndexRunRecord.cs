namespace Contoso.Atlas.Indexer.Pipeline;

public enum IndexRunStatus { Queued, Running, Completed, Cancelled, Interrupted, Failed }

public sealed record RunVersions(
    string ChatModel, string ChatDigest, string EmbeddingModel, string EmbeddingDigest,
    string OllamaVersion,                              // from GET /api/version
    string Normalizer, string Chunker,                 // norm-v1, chunker@v1
    IReadOnlyDictionary<string, string> Prompts,       // extraction@v1, community-report@v1, ...
    IReadOnlyDictionary<string, string> Packages,      // informational versions read at startup
    string GraphStore, string? Gds);                   // server version; GDS only on Neo4j

public sealed record StageProgress(int Total, int Done, int Skipped, int Quarantined,
    long CacheHits, long CacheMisses, long InputTokens, long OutputTokens);

public sealed record RunAttempt(DateTimeOffset Started, DateTimeOffset? Ended,
    IndexRunStatus Status, string? Error);

public sealed record DocumentFingerprint(string ContentHash, string AclGroup);

public sealed record IndexRunRecord
{
    public required string RunId { get; init; }              // atlas-index-r1, atlas-index-r2, ...
    public required string CorpusVersion { get; init; }      // "atlas-corpus v1.0"
    public string? PreviousRunId { get; init; }              // set on incremental runs
    public required RunVersions Versions { get; init; }
    public required IReadOnlyDictionary<string, string> Settings { get; init; }
    public IndexRunStatus Status { get; set; }
    public List<RunAttempt> Attempts { get; init; } = [];
    public Dictionary<string, StageProgress> Stages { get; init; } = [];
    public Dictionary<string, DocumentFingerprint> Documents { get; init; } = [];

    /// <summary>Chapter 19: what the worker runs when it picks this Queued record up (the run store is the queue).</summary>
    public IndexRunRequest? Request { get; set; }

    /// <summary>Chapter 19: set by the cancel endpoint in another process; the worker polls it every Atlas:Serving:PollInterval and cancels the run's token.</summary>
    public bool CancelRequested { get; set; }

    /// <summary>Chapter 20: the units this run quarantined (ids and documents), and whether someone reviewed the list.</summary>
    public List<QuarantineEntry> Quarantined { get; set; } = [];
    public bool QuarantineReviewed { get; set; } = true;
}

/// <summary>The body of POST /api/index/runs: a new run over a corpus folder, a resume or replay of a run, or an update.</summary>
/// <param name="Corpus">A corpus folder such as corpus/atlas-corpus-v1.0, for a new run or an update.</param>
/// <param name="ResumeRunId">An interrupted, cancelled or failed run to resume (or, with Replay, a completed run to replay).</param>
/// <param name="PreviousRunId">For an incremental update: the completed run whose manifest the corpus is diffed against.</param>
/// <param name="Replay">Rerun <paramref name="ResumeRunId"/> ignoring its stage outputs, so every call goes through the cache.</param>
public sealed record StartIndexRun(string? Corpus = null, string? ResumeRunId = null, string? PreviousRunId = null, bool Replay = false);

public enum IndexRunMode { New, Resume, Replay, Update }

/// <summary>What the worker runs: stored on the Queued record (Chapter 19; Chapter 13 read it from a channel).</summary>
public sealed record IndexRunRequest(string RunId, string CorpusPath, IndexRunMode Mode, string? PreviousRunId);

/// <summary>TryQueueAsync's answer: the queued request, or the field that refused a resume, or neither (a run is already waiting).</summary>
public sealed record QueueResult(IndexRunRequest? Request, string? MismatchedField);

/// <summary>The versions and output-shaping settings of the current configuration, as a new run would record them.</summary>
public sealed record RunConfiguration(RunVersions Versions, IReadOnlyDictionary<string, string> Settings);

public static class RunComparison
{
    /// <summary>Settings recorded for comparison only; a resume ignores them.</summary>
    public static readonly IReadOnlySet<string> Informational =
        new HashSet<string>(StringComparer.Ordinal) { "Atlas:Indexing:MaxDegreeOfParallelism" };

    /// <summary>
    /// The first field that differs between a run record and the current configuration, or null when a resume may
    /// proceed. Field by field, because RunVersions holds dictionaries and record equality compares those by reference.
    /// The Ollama and store server versions and the package versions are informational and not compared.
    /// </summary>
    public static string? FirstDifference(RunVersions recorded, IReadOnlyDictionary<string, string> recordedSettings,
        RunConfiguration current)
    {
        var v = current.Versions;
        if (recorded.ChatModel != v.ChatModel) return "Versions.ChatModel";
        if (recorded.ChatDigest != v.ChatDigest) return "Versions.ChatDigest";
        if (recorded.EmbeddingModel != v.EmbeddingModel) return "Versions.EmbeddingModel";
        if (recorded.EmbeddingDigest != v.EmbeddingDigest) return "Versions.EmbeddingDigest";
        if (recorded.Normalizer != v.Normalizer) return "Versions.Normalizer";
        if (recorded.Chunker != v.Chunker) return "Versions.Chunker";
        if (DictionaryDifference(recorded.Prompts, v.Prompts, null) is { } prompt) return $"Versions.Prompts[{prompt}]";
        if (DictionaryDifference(recordedSettings, current.Settings, Informational) is { } setting) return $"Settings[{setting}]";
        return null;
    }

    private static string? DictionaryDifference(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b,
        IReadOnlySet<string>? ignored) =>
        a.Keys.Union(b.Keys).Where(k => ignored?.Contains(k) != true).Order(StringComparer.Ordinal)
            .FirstOrDefault(k => a.GetValueOrDefault(k) != b.GetValueOrDefault(k));
}

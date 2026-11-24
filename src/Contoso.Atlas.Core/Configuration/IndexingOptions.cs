namespace Contoso.Atlas.Core.Configuration;

/// <summary>
/// Atlas:Indexing (Chapter 13). <see cref="MaxDegreeOfParallelism"/> matches OLLAMA_NUM_PARALLEL; the three paths hold
/// the persistent response cache, the hash-keyed stage outputs and the run records. Relative paths are resolved
/// against the process's working directory (the labs resolve them against the repository root).
/// </summary>
public sealed class IndexingOptions
{
    public const string SectionName = "Atlas:Indexing";

    /// <summary>Concurrent model calls in a streaming stage: equal to the server's OLLAMA_NUM_PARALLEL (2).</summary>
    public int MaxDegreeOfParallelism { get; set; } = 2;

    /// <summary>The file-backed response cache of the extraction client (git-ignored).</summary>
    public string CachePath { get; set; } = "index/cache/";

    /// <summary>One JSON file per stage output, under &lt;OutputsPath&gt;/&lt;stage&gt;/.</summary>
    public string OutputsPath { get; set; } = "index/outputs/";

    /// <summary>One JSON run record per run, &lt;RunsPath&gt;/atlas-index-r1.json and so on.</summary>
    public string RunsPath { get; set; } = "index/runs/";

    /// <summary>The folder that holds corpus snapshots; a run record names its snapshot by folder.</summary>
    public string CorpusRoot { get; set; } = "corpus";

    /// <summary>Table 12.2's r and P for the report stage's context budget.</summary>
    public double TokenizerRatio { get; set; } = 1.3;

    public int ReportTemplateTokens { get; set; } = 1000;

    /// <summary>How often progress counters are flushed to the run record (and at every stage boundary).</summary>
    public TimeSpan ProgressFlushInterval { get; set; } = TimeSpan.FromSeconds(5);
}

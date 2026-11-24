namespace Contoso.Atlas.Core.Configuration;

public sealed class AtlasOptions
{
    public const string SectionName = "Atlas";
    public OllamaOptions Ollama { get; set; } = new();
    public ModelOptions Models { get; set; } = new();
    public ChunkingOptions Chunking { get; set; } = new();
    public SearchOptions Search { get; set; } = new();
}

public sealed class OllamaOptions { public Uri Endpoint { get; set; } = new("http://localhost:11434"); }

public sealed class ModelOptions
{
    public string Chat { get; set; } = "";
    public string Embedding { get; set; } = "";

    // Chapter 4: the models behind the keyed clients (Atlas:Llm:<key> holds each client's runtime settings).
    public string ExtractionModel { get; set; } = "";
    public string AnsweringModel { get; set; } = "";
    public string JudgeModel { get; set; } = "";
}

public sealed class ChunkingOptions
{
    public int Size { get; set; } = 600;
    public int Overlap { get; set; } = 100;

    /// <summary>
    /// Chapter 20: hidden blocks (Chapter 5's html.hidden-text) stay out of the chunker's input; the parse report keeps
    /// the finding for audit. Exercise 2 switches the strip off.
    /// </summary>
    public bool StripHiddenBlocks { get; set; } = true;
}

/// <summary>Atlas:Search. LocalSearchOptions lives with local search (Listing 14.6).</summary>
public sealed class SearchOptions
{
    public Search.Local.LocalSearchOptions Local { get; set; } = new();

    /// <summary>The index's as-of date that answers treat as today (2026-03-02), never the machine clock.</summary>
    public DateOnly AsOf { get; set; } = new(2026, 3, 2);

    /// <summary>r, the tiktoken-to-qwen3 ratio from Chapter 6, used in every answering budget (1.3 is pessimistic).</summary>
    public double TokenizerRatio { get; set; } = 1.3;
}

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
}

public sealed class SearchOptions { public LocalSearchOptions Local { get; set; } = new(); }
public sealed class LocalSearchOptions { public int MaxTokens { get; set; } = 12000; }

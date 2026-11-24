namespace Contoso.Atlas.Core.Embeddings;

/// <summary>Atlas:Embedding, with the model name from Atlas:Models:Embedding.</summary>
public sealed class EmbeddingOptions
{
    public const string SectionName = "Atlas:Embedding";

    /// <summary>The cap on prefix plus input, in tiktoken tokens (Section 10.2: 2,048 ÷ r_nomic, less about 10%).</summary>
    public int MaxInputTokens { get; set; } = 1400;

    /// <summary>The first 12 hex characters of the embedding model's digest, recorded like Chapter 3's chat digests.</summary>
    public string Digest { get; set; } = "";

    /// <summary>Inputs per /api/embed request.</summary>
    public int BatchSize { get; set; } = 32;

    public string Model { get; set; } = "nomic-embed-text";

    public int Dimensions { get; set; } = 768;

    /// <summary>The space every vector written with these options belongs to.</summary>
    public EmbeddingSpace Space => new(Model, Digest, Dimensions, EmbeddingInputs.PrefixConvention);
}

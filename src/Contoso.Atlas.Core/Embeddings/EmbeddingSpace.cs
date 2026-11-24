namespace Contoso.Atlas.Core.Embeddings;

public sealed record EmbeddingSpace(string Model, string Digest, int Dimensions, string Prefixes)
{
    public override string ToString() => $"{Model}@{Digest}/{Dimensions}/{Prefixes}";   // e.g. nomic-embed-text@<digest12>/768/nomic-task-v1
}

public static class EmbeddingSpaceGuard
{
    public static async Task EnsureSingleSpaceAsync(
        IVectorIndex index, VectorTarget target, EmbeddingSpace current, CancellationToken ct)
    {
        IReadOnlyList<string> stored = await index.GetSpacesAsync(target, ct);   // distinct non-null values
        var foreign = stored.Where(s => s != current.ToString()).ToList();
        if (foreign.Count > 0)
            throw new InvalidOperationException(
                $"{target} holds vectors from {string.Join(", ", foreign)}; re-embed before searching with {current}.");
    }
}

/// <summary>
/// The embedding stage's startup check: the digest Ollama serves for the embedding model must equal
/// Atlas:Embedding:Digest, so a re-pulled tag stops the stage before it writes a single vector.
/// </summary>
public static class EmbeddingDigestCheck
{
    /// <param name="served">The first 12 hex characters of the digest Ollama reports, or null when the model is missing.</param>
    public static void EnsureMatches(string? served, EmbeddingOptions options)
    {
        if (served is null)
            throw new InvalidOperationException($"Ollama doesn't serve '{options.Model}'. Run `ollama pull {options.Model}`.");
        if (options.Digest == "")
            throw new InvalidOperationException(
                $"Atlas:Embedding:Digest is empty. Record the digest Ollama serves for {options.Model} " +
                $"(Atlas__Embedding__Digest={served}) before the first vector is written.");
        if (!string.Equals(served, options.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Ollama serves {options.Model} with digest {served}, but Atlas:Embedding:Digest is {options.Digest}. " +
                "The weights changed, and with them the embedding space: re-embed every target after updating the digest.");
    }
}

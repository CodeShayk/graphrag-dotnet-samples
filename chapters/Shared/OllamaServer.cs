using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Contoso.Atlas.Labs;

/// <summary>
/// Diagnostic calls to the Ollama server for lab setup lines: reachability, version, model digests (/api/tags)
/// and the context a loaded model was given (/api/ps). Pipeline code never calls these endpoints.
/// </summary>
public sealed class OllamaServer(Uri endpoint) : IDisposable
{
    private readonly HttpClient _http = new() { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(10) };

    public Uri Endpoint => endpoint;

    /// <summary>Fails fast with a clear message when Ollama isn't listening.</summary>
    public async Task<string> EnsureReachableAsync(CancellationToken ct)
    {
        try
        {
            return await GetVersionAsync(ct) ?? "unknown";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new LabUsageException(
                $"Ollama isn't reachable at {endpoint} ({ex.Message}). Start it with `ollama serve` " +
                "(OLLAMA_NUM_PARALLEL=2, OLLAMA_NO_CLOUD=1) and pull the models this lab uses.");
        }
    }

    public async Task<string?> GetVersionAsync(CancellationToken ct) =>
        (await _http.GetFromJsonAsync<VersionReply>("/api/version", ct))?.Version;

    /// <summary>The full digest of an installed model, or null when it isn't installed.</summary>
    public async Task<string?> GetDigestAsync(string model, CancellationToken ct)
    {
        var tags = await _http.GetFromJsonAsync<TagsReply>("/api/tags", ct);
        return tags?.Models?.FirstOrDefault(m => SameModel(m.Name, model) || SameModel(m.Model, model))?.Digest;
    }

    /// <summary>The context length Ollama loaded a running model with (the CONTEXT column of `ollama ps`).</summary>
    public async Task<int?> GetLoadedContextAsync(string model, CancellationToken ct)
    {
        var running = await _http.GetFromJsonAsync<PsReply>("/api/ps", ct);
        return running?.Models?.FirstOrDefault(m => SameModel(m.Name, model) || SameModel(m.Model, model))?.ContextLength;
    }

    /// <summary>
    /// Chapter 10: sends one /api/embed request with <paramref name="inputs"/> and returns the prompt_eval_count Ollama
    /// reports for it, the embedder's own token count for the whole batch (null when the server doesn't report it).
    /// </summary>
    public async Task<long?> EmbedTokenCountAsync(string model, IReadOnlyList<string> inputs, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync("/api/embed", new EmbedRequest(model, inputs), ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<EmbedReply>(ct))?.PromptEvalCount;
    }

    public async Task EnsureModelInstalledAsync(string model, CancellationToken ct)
    {
        if (await GetDigestAsync(model, ct) is null)
            throw new LabUsageException($"Model '{model}' isn't installed in Ollama. Run `ollama pull {model}` (or `ollama create` for a derived model).");
    }

    /// <summary>The first 12 hex characters of a digest, the form Atlas records in setup lines.</summary>
    public static string? Short(string? digest)
    {
        if (digest is null) return null;
        var hex = digest.Replace("sha256:", "", StringComparison.Ordinal);
        return hex[..Math.Min(12, hex.Length)];
    }

    private static bool SameModel(string? listed, string wanted) =>
        listed is not null && (string.Equals(listed, wanted, StringComparison.OrdinalIgnoreCase)
                               || string.Equals(listed, wanted + ":latest", StringComparison.OrdinalIgnoreCase));

    public void Dispose() => _http.Dispose();

    private sealed record VersionReply([property: JsonPropertyName("version")] string? Version);

    private sealed record TagsReply([property: JsonPropertyName("models")] List<TagModel>? Models);

    private sealed record TagModel(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("digest")] string? Digest);

    private sealed record EmbedRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] IReadOnlyList<string> Input);

    private sealed record EmbedReply([property: JsonPropertyName("prompt_eval_count")] long? PromptEvalCount);

    private sealed record PsReply([property: JsonPropertyName("models")] List<PsModel>? Models);

    private sealed record PsModel(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("context_length")] int? ContextLength);
}

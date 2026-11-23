using System.Text.Json;
using System.Text.Json.Serialization;

namespace Contoso.Atlas.Core.Baseline;

/// <summary>
/// The conditions of one baseline run, written as the first line of each baseline log: models and their digests,
/// the Ollama version, the loaded context Ollama reported for the chat model (/api/ps), temperature and seed,
/// the tokenizer behind the estimates, the machine, the corpus version, the chunk size and overlap, and k.
/// </summary>
public sealed record BaselineLogHeader(
    string ChatModel, string? ChatModelDigest,
    string EmbeddingModel, string? EmbeddingModelDigest,
    string? OllamaVersion, int? LoadedContext,
    float Temperature, long? Seed,
    string Tokenizer, string Machine, string CorpusVersion,
    int ChunkSize, int ChunkOverlap, int K,
    DateTimeOffset StartedUtc)
{
    public string Kind { get; init; } = "header";
}

/// <summary>Reads and writes baseline logs: a header line followed by one <see cref="BaselineLogEntry"/> per line.</summary>
public static class BaselineLog
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string FileName(int k) => $"baseline-k{k}.jsonl";

    public static async Task WriteAsync(string path, BaselineLogHeader header, IEnumerable<BaselineLogEntry> entries, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await using var writer = new StreamWriter(path, append: false, new System.Text.UTF8Encoding(false));
        await writer.WriteLineAsync(JsonSerializer.Serialize(header, Json).AsMemory(), ct);
        foreach (var entry in entries)
            await writer.WriteLineAsync(JsonSerializer.Serialize(entry, Json).AsMemory(), ct);
    }

    public static async Task<(BaselineLogHeader? Header, IReadOnlyList<BaselineLogEntry> Entries)> ReadAsync(string path, CancellationToken ct)
    {
        BaselineLogHeader? header = null;
        var entries = new List<BaselineLogEntry>();
        foreach (var line in await File.ReadAllLinesAsync(path, ct))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var json = JsonDocument.Parse(line);
            if (json.RootElement.TryGetProperty("Kind", out var kind) && kind.GetString() == "header")
                header = json.RootElement.Deserialize<BaselineLogHeader>(Json);
            else
                entries.Add(json.RootElement.Deserialize<BaselineLogEntry>(Json)
                    ?? throw new InvalidDataException($"Unreadable log entry in {path}."));
        }
        return (header, entries);
    }
}

using System.Text.Json;
using Contoso.Atlas.Core.Extraction;

namespace Contoso.Atlas.Labs;

/// <summary>
/// One text unit's extraction as Chapter 7's lab writes it (one JSON object per line) and Chapter 8's lab reads it:
/// the unit's provenance (document, index, overlap, ACL group, document source date and text), the validated result,
/// the first-pass result, claims with their provenance, injection flags, and what the call cost.
/// </summary>
public sealed record UnitRecord(
    string Set, string UnitId, string DocumentId, string Type, int ChunkIndex, int OverlapTokens, string AclGroup,
    DateOnly? SourceDate, string Text, string? Failure, string Raw, ExtractionResult Result, ExtractionResult? FirstPass,
    IReadOnlyList<ClaimRecord> Claims, IReadOnlyList<string> Flags,
    int Calls, long InputTokens, long OutputTokens, double ElapsedSeconds, int Stripped, int Corrections,
    IReadOnlyList<string> Failures, IReadOnlyList<string> Dropped,
    bool ClaimsQualified, IReadOnlyList<string> ClaimFailures, IReadOnlyList<string> ClaimsDropped, int ClaimDatesNulled,
    IReadOnlyList<string> RawReplies);

public static class ExtractionCapture
{
    public const string Chapter07Folder = "Chapter07-Extracting-Entities";

    /// <summary>The full-corpus run Chapter 8 starts from.</summary>
    public const string FullRunFile = "extraction-full.jsonl";

    public const string QuarantineFile = "quarantine-full.jsonl";

    public static string SampleFile(int sample, int gleanings) => $"extract-sample{sample}-g{gleanings}.jsonl";

    /// <summary>Writes a setup line ({"setup": ...}) followed by one record per line.</summary>
    public static async Task WriteAsync(string path, string setup, IEnumerable<UnitRecord> records, CancellationToken ct) =>
        await File.WriteAllLinesAsync(path,
            [JsonSerializer.Serialize(new { setup }, LabCorpus.JsonLines), .. records.Select(r => JsonSerializer.Serialize(r, LabCorpus.JsonLines))], ct);

    /// <summary>Reads a capture: its setup line and its records.</summary>
    public static async Task<(string Setup, IReadOnlyList<UnitRecord> Records)> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            throw new LabUsageException($"'{path}' doesn't exist. Run Chapter 7's extract command first.");
        var lines = (await File.ReadAllLinesAsync(path, ct)).Where(l => l.Length > 0).ToList();
        var setup = lines.Count > 0 && JsonDocument.Parse(lines[0]).RootElement.TryGetProperty("setup", out var s) ? s.GetString() ?? "" : "";
        var records = lines.Skip(setup.Length > 0 ? 1 : 0)
            .Select(l => JsonSerializer.Deserialize<UnitRecord>(l, LabCorpus.JsonLines)!)
            .ToList();
        return (setup, records);
    }
}

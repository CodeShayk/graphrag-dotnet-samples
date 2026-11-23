namespace Contoso.Atlas.Core.Baseline;

public sealed record RetrievedChunk(string ChunkId, string DocumentId, double? Score);

public sealed record BaselineLogEntry(
    string QuestionId, int K, string Question,
    IReadOnlyList<RetrievedChunk> Retrieved,
    int EstimatedPromptTokens, long? InputTokenCount, long? OutputTokenCount,
    long LatencyMs, string Answer,
    IReadOnlyList<string> CitedIds, IReadOnlyList<string> UnsuppliedCitations);

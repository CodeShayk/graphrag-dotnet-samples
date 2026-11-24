using System.Text.Json;
using Contoso.Atlas.Core.Search.Routing;
using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Core.Evaluation;

/// <summary>
/// One evaluation run's record: the question file and version, configurations, seeds, both temperatures, the
/// answering and judge models with their digests, the judge prompt and the setup. A judge change makes every earlier
/// win rate incomparable, so all of it is stored.
/// </summary>
public sealed record EvalRunRecord(
    string RunId, string QuestionsFile, string QuestionsVersion, IReadOnlyList<string> Configs, IReadOnlyList<long> Seeds,
    float AnswerTemperature, string AnsweringModel, string AnsweringDigest, string Machine, string OllamaVersion,
    string StorageProvider, string BaselineCorpus, DateTimeOffset Started)
{
    public DateTimeOffset? AnswersFinished { get; init; }
    public float? JudgeTemperature { get; init; }
    public string? JudgeModel { get; init; }
    public string? JudgeDigest { get; init; }
    public string? JudgePrompt { get; init; }
    public string? JudgeLicence { get; init; }
    public DateTimeOffset? JudgeFinished { get; init; }
    public long? AnswerCacheHits { get; init; }
    public long? AnswerCacheMisses { get; init; }
}

/// <summary>One answer from one configuration and seed, with what the retrieval and groundedness checks need.</summary>
public sealed record EvalAnswer(
    string QuestionId, string Config, long Seed, string Mode, string DecidedBy, string RouteReason, string Text,
    bool Refused, bool Declined, IReadOnlyList<string> CitedDocuments, IReadOnlyList<string> RankedDocuments,
    IReadOnlyList<string> SearchedDocuments, string SuppliedContext, GateCounters? Gate, int Words, long? InputTokens,
    bool ProbeSuspect, double Seconds, string? Error)
{
    public static int CountWords(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}

public sealed record EvalJudgment(string QuestionId, string Config, long Seed, string Criterion, Outcome Outcome);
public sealed record EvalGroundedness(string QuestionId, string Config, long Seed, double? Score);
public sealed record EdgeCheckResult(string QuestionId, ExpectedEdge Edge, bool Passed, string Detail);
public sealed record ReportGroundedness(string CommunityId, double? Score);
public sealed record JudgeAgreement(double? PairwiseKappa, int PairwiseLabels, double? GroundednessKappa, int GroundednessLabels);

/// <summary>eval/runs/{runId}: run.json plus one JSON-lines file per kind of result, appended as results arrive.</summary>
public sealed class EvalRunStore(string root)
{
    public const string Answers = "answers.jsonl", Judgments = "judgments.jsonl", Groundedness = "groundedness.jsonl",
        Edges = "edges.jsonl", Reports = "report-groundedness.jsonl", AgreementFile = "agreement.json";

    private static readonly JsonSerializerOptions Json = EvalQuestionSet.Json;
    private readonly Lock _gate = new();

    public string Root => root;

    public string RunDirectory(string runId) => Path.Combine(root, runId);

    /// <summary>eval-r1, eval-r2, …: one past the highest existing run.</summary>
    public string NextRunId()
    {
        if (!Directory.Exists(root)) return "eval-r1";
        var numbers = Directory.EnumerateDirectories(root).Select(Path.GetFileName)
            .Select(n => n is not null && n.StartsWith("eval-r", StringComparison.Ordinal) && int.TryParse(n[6..], out var i) ? i : 0);
        return $"eval-r{numbers.DefaultIfEmpty(0).Max() + 1}";
    }

    public static bool IsRunId(string id) => id.StartsWith("eval-r", StringComparison.Ordinal) && int.TryParse(id[6..], out var n) && n > 0;

    public bool Exists(string runId) => File.Exists(Path.Combine(RunDirectory(runId), "run.json"));

    public void WriteRecord(EvalRunRecord record)
    {
        Directory.CreateDirectory(RunDirectory(record.RunId));
        File.WriteAllText(Path.Combine(RunDirectory(record.RunId), "run.json"), JsonSerializer.Serialize(record, new JsonSerializerOptions(Json) { WriteIndented = true }));
    }

    public EvalRunRecord ReadRecord(string runId) =>
        JsonSerializer.Deserialize<EvalRunRecord>(File.ReadAllText(Path.Combine(RunDirectory(runId), "run.json")), Json)
        ?? throw new InvalidOperationException($"{runId}/run.json is empty.");

    public void Append<T>(string runId, string file, T item)
    {
        var line = JsonSerializer.Serialize(item, Json) + "\n";
        lock (_gate) File.AppendAllText(Path.Combine(RunDirectory(runId), file), line);
    }

    public IReadOnlyList<T> Read<T>(string runId, string file)
    {
        var path = Path.Combine(RunDirectory(runId), file);
        if (!File.Exists(path)) return [];
        return [.. File.ReadLines(path).Where(l => l.Length > 0).Select(l => JsonSerializer.Deserialize<T>(l, Json)!)];
    }

    public void WriteJson<T>(string runId, string file, T value) =>
        File.WriteAllText(Path.Combine(RunDirectory(runId), file), JsonSerializer.Serialize(value, new JsonSerializerOptions(Json) { WriteIndented = true }));

    public T? ReadJson<T>(string runId, string file) where T : class
    {
        var path = Path.Combine(RunDirectory(runId), file);
        return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;
    }
}

/// <summary>
/// The extraction layer's per-question edge check: a RELATED edge joins the two entities in either direction and at
/// least one text unit in its provenance belongs to the named document. It reads the store and makes no model call.
/// </summary>
public static class EdgeCheck
{
    public static EdgeCheckResult Evaluate(string questionId, ExpectedEdge edge, IEnumerable<GraphRelationship> relationships,
        IReadOnlyDictionary<string, string> unitDocuments)
    {
        var joining = relationships.Where(r => r.SourceId == edge.EntityA && r.TargetId == edge.EntityB
                                            || r.SourceId == edge.EntityB && r.TargetId == edge.EntityA).ToList();
        if (joining.Count == 0) return new(questionId, edge, false, "no RELATED edge between the two entities");
        var documents = joining.SelectMany(r => r.TextUnitIds).Where(unitDocuments.ContainsKey).Select(u => unitDocuments[u])
            .Distinct(StringComparer.Ordinal).ToList();
        return documents.Contains(edge.DocumentId)
            ? new(questionId, edge, true, $"edge found with provenance in {edge.DocumentId}")
            : new(questionId, edge, false, $"edge found, provenance only in {(documents.Count == 0 ? "no stored unit" : string.Join(", ", documents))}");
    }

    /// <summary>Reads EntityA's relationships (one uncapped hop) and their units' documents, on either backend.</summary>
    public static async Task<EdgeCheckResult> CheckAsync(IGraphStore store, string questionId, ExpectedEdge edge, CancellationToken ct)
    {
        var fetched = await store.GetNeighbourhoodAsync([edge.EntityA], [], 10_000, false, ct);
        var relationships = fetched.Select(f => f.Relationship).ToList();
        var units = await store.GetTextUnitsAsync([.. relationships.SelectMany(r => r.TextUnitIds).Distinct()], ct);
        return Evaluate(questionId, edge, relationships, units.ToDictionary(u => u.Id, u => u.DocumentId, StringComparer.Ordinal));
    }
}

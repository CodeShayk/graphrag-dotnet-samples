using System.Text.Json;
using System.Text.Json.Serialization;

namespace Contoso.Atlas.Core.Evaluation;

public enum QuestionType { Local, MultiHop, Global, Temporal, Refusal, Permission }

public sealed record ExpectedEvidence(string DocumentId, string? SectionPath);

// Undirected: passes when a RELATED edge joins EntityA and EntityB in either direction
// and at least one text unit in its provenance belongs to DocumentId.
public sealed record ExpectedEdge(string EntityA, string EntityB, string DocumentId);

public sealed record EvalQuestion(
    string Id,
    QuestionType Type,
    string Text,
    IReadOnlyList<string> Scopes,          // access groups the caller holds
    IReadOnlyList<ExpectedEvidence> Evidence,
    IReadOnlyList<ExpectedEdge> Edges,      // extraction-layer check
    IReadOnlyList<string> AnswerPoints,     // "a|b" means either spelling counts
    IReadOnlyList<string> MustNotContain)   // mechanical leak and injection checks
{
    /// <summary>The seven signature questions keep their ids q1 to q7 (in-sample for every graph mode).</summary>
    public bool IsSignature => Id.Length == 2 && Id[0] == 'q' && Id[1] is >= '1' and <= '7';

    /// <summary>Judged in pairs against the baseline and scored for groundedness: the 32 answerable questions.</summary>
    public bool IsJudged => Type is QuestionType.Local or QuestionType.MultiHop or QuestionType.Global or QuestionType.Temporal;
}

/// <summary>A frozen question file: eval/questions@v1.json. Edits bump the version; two versions are never compared.</summary>
public sealed record EvalQuestionSet(string Version, IReadOnlyList<EvalQuestion> Questions)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false,
    };

    public static EvalQuestionSet Load(string path)
    {
        var file = JsonSerializer.Deserialize<QuestionFile>(File.ReadAllText(path), Json)
                   ?? throw new InvalidOperationException($"'{path}' holds no questions.");
        var duplicates = file.Questions.GroupBy(q => q.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (duplicates.Count > 0) throw new InvalidOperationException($"Duplicate question ids in '{path}': {string.Join(", ", duplicates)}.");
        return new EvalQuestionSet(file.Version, file.Questions);
    }

    private sealed record QuestionFile(string Version, List<EvalQuestion> Questions);
}

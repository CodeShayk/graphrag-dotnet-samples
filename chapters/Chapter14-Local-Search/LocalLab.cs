using System.Text.Json;
using Contoso.Atlas.Core.Baseline;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter14;

/// <summary>What the lab checks for Q1: the four dependency edges, the owner rows behind them and the similarity-pool ranks.</summary>
public static class Q1Checks
{
    public static readonly (string A, string B)[] DependencyEdges =
    [
        ("vendor:fabrikam-payments", "service:payments-gateway"),
        ("vendor:fabrikam-payments", "service:refund-worker"),
        ("service:billing-service", "service:payments-gateway"),
        ("service:carrier-portal", "service:payments-gateway"),
    ];

    public static readonly string[] Services =
        ["service:payments-gateway", "service:refund-worker", "service:billing-service", "service:carrier-portal"];

    /// <summary>Which dependency edges reached the context as R rows, in either stored direction.</summary>
    public static IReadOnlyList<(string A, string B, string? Handle)> SurvivingEdges(LocalContext context) =>
        [.. DependencyEdges.Select(d => (d.A, d.B, context.Relationships
            .Where(p => p.Value.Kind == "" && ((p.Value.SourceId == d.A && p.Value.TargetId == d.B) || (p.Value.SourceId == d.B && p.Value.TargetId == d.A)))
            .Select(p => p.Key).FirstOrDefault()))];

    /// <summary>The services whose owning team reached the context (an OWNS row into the service).</summary>
    public static IReadOnlyList<string> OwnedServices(LocalContext context) =>
        [.. Services.Where(s => context.Relationships.Values.Any(r => r.Kind == "OWNS" && r.TargetId == s))];

    /// <summary>The 1-based rank of an entity in the similarity pool, or null when it fell outside it.</summary>
    public static int? PoolRank(SeedResult seeds, string entityId)
    {
        var order = seeds.Similarity.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key).ToList();
        var index = order.IndexOf(entityId);
        return index < 0 ? null : index + 1;
    }
}

/// <summary>The ask command.</summary>
public static class LocalLab
{
    public const string BaselineFolder = "Chapter02-Vector-RAG-Baseline";

    public static async Task<int> AskAsync(IServiceProvider services, string questionArg, bool compareBaseline, CancellationToken ct)
    {
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        var embedding = services.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
        var answering = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("answering");   // validates
        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        string ollamaVersion;
        using (var server = new OllamaServer(atlas.Ollama.Endpoint))
        {
            ollamaVersion = await server.EnsureReachableAsync(ct);
            await server.EnsureModelInstalledAsync(answering.Model, ct);
            try
            {
                EmbeddingDigestCheck.EnsureMatches(OllamaServer.Short(await server.GetDigestAsync(embedding.Model, ct)), embedding);
            }
            catch (InvalidOperationException ex)
            {
                throw new LabUsageException(ex.Message);
            }
        }

        var (id, question) = LabQuestions.Resolve(questionArg);
        var o = atlas.Search.Local;
        var setup = $"{Environment.MachineName} · {answering.Model} (digest {answering.Digest}) · num_ctx {answering.NumCtx} · " +
                    $"Ollama {ollamaVersion} · {storage.Provider} · MaxTokens {o.MaxTokens}, TextUnitProp {o.TextUnitProp}, " +
                    $"CommunityProp {o.CommunityProp}, top_k_entities {o.TopKEntities}, hub cap {o.MaxRelationshipsPerEntity}, " +
                    $"r {atlas.Search.TokenizerRatio} · as of {atlas.Search.AsOf:yyyy-MM-dd} · operator scope · {DateTimeOffset.Now:yyyy-MM-dd}";
        Console.WriteLine(setup);
        Console.WriteLine($"{id}: {question}");

        var result = await services.GetRequiredService<LocalSearch>().AskAsync(question, AccessScopes.Operator, ct);
        var context = result.Context;

        Console.WriteLine();
        Console.WriteLine("Seeds (via, similarity):");
        foreach (var s in result.Seeds.Seeds)
            Console.WriteLine($"  {s.EntityId,-40} {s.Via,-16} {s.Similarity:F3}");
        Console.WriteLine($"Expansion: {result.Candidates.Edges.Count} relationships kept ({result.Candidates.Edges.Count(e => e.Pinned)} pinned), " +
                          $"{result.Candidates.Entities.Count} entities, {result.Candidates.Units.Count} candidate excerpts " +
                          $"({result.Candidates.UnitsDroppedByAccess} dropped by access scope), {result.Candidates.Reports.Count} candidate reports");

        var b = context.Budget;
        Console.WriteLine($"Budget: P = {result.FixedPromptTokens} tiktoken tokens -> X = {b.Total} (text units {b.TextUnits}, reports {b.Reports}, " +
                          $"entities and relationships {b.EntitiesAndRelationships}){(result.Rebuilt ? " · rebuilt once at 3/4 after a suspect probe" : "")}");
        Console.WriteLine($"Pool tokens used: entities and relationships {context.Used.EntitiesAndRelationships}, reports {context.Used.Reports}, " +
                          $"text units {context.Used.TextUnits} (inherited {context.Used.Inherited} unused tokens)");
        Console.WriteLine($"Rows: {context.Searched.Entities} E, {context.Searched.Relationships} R, {context.Searched.Reports} C, {context.Searched.TextUnits} S");

        object? q1 = null;
        if (id == "Q1")
        {
            var edges = Q1Checks.SurvivingEdges(context);
            var owned = Q1Checks.OwnedServices(context);
            var ranks = new[] { "service:billing-service", "service:carrier-portal" }
                .Select(e => (Entity: e, Rank: Q1Checks.PoolRank(result.Seeds, e))).ToList();
            Console.WriteLine($"Dependency edges kept: {edges.Count(e => e.Handle is not null)} of 4; owner rows: {owned.Count} of 4");
            foreach (var (a, bb, handle) in edges) Console.WriteLine($"  {a} -- {bb}: {handle ?? "missing"}");
            foreach (var (entity, rank) in ranks)
                Console.WriteLine($"  similarity-pool rank of {entity}: {(rank is null ? $"outside the {o.SimilarityPool}-entity pool" : rank.ToString())}");
            q1 = new { edges = edges.Select(e => new { e.A, e.B, e.Handle }), owned, ranks = ranks.Select(r => new { r.Entity, r.Rank }) };
        }

        var answer = result.Answer;
        Console.WriteLine();
        Console.WriteLine(answer.Text);
        Console.WriteLine();
        if (answer.NotFoundAnswer) Console.WriteLine($"Searched: {answer.Searched}");
        Console.WriteLine("Sources");
        foreach (var group in answer.Citations.GroupBy(c => c.Handle))
            foreach (var citation in group.DistinctBy(c => c.ToString()))
                Console.WriteLine($"  [{group.Key}] {citation}");
        if (answer.Unsupplied.Count > 0)
            Console.WriteLine($"Unsupplied handles marked [unsupported]: {string.Join(", ", answer.Unsupplied)}");
        Console.WriteLine($"Prompt tokens: estimate {answer.EstimatedTokens} (tiktoken) vs InputTokenCount {answer.InputTokenCount?.ToString() ?? "not reported"}");

        BaselineLogEntry? baseline = null;
        if (compareBaseline)
        {
            var path = Path.Combine(LabPaths.ChapterCaptures(BaselineFolder), BaselineLog.FileName(20));
            if (!File.Exists(path))
                Console.WriteLine($"No baseline log at {Rel(path)}: run Chapter 2's `baseline --k 5 --k 20` first.");
            else
            {
                var (_, entries) = await BaselineLog.ReadAsync(path, ct);
                baseline = entries.FirstOrDefault(e => e.QuestionId == id);
                Console.WriteLine();
                Console.WriteLine(baseline is null ? $"The k=20 baseline log has no entry for {id}." : $"Chapter 2 baseline (k=20) for {id}:");
                if (baseline is not null)
                {
                    Console.WriteLine($"  retrieved documents: {string.Join(", ", baseline.Retrieved.Select(r => r.DocumentId).Distinct())}");
                    Console.WriteLine($"  cited: {string.Join(", ", baseline.CitedIds)}");
                    Console.WriteLine($"  answer: {baseline.Answer.ReplaceLineEndings(" ")}");
                    Console.WriteLine($"  local search cites: {string.Join(", ", answer.Citations.Select(c => c.DocumentId).Distinct())}");
                }
            }
        }

        var capture = Path.Combine(LabPaths.CapturesDirectory, $"ask-{id.ToLowerInvariant()}-k{o.TopKEntities}-cap{o.MaxRelationshipsPerEntity}.json");
        await File.WriteAllTextAsync(capture, JsonSerializer.Serialize(new
        {
            setup, id, question, seeds = result.Seeds.Seeds, budget = context.Budget, used = context.Used, searched = context.Searched,
            q1, answer = answer.Text, citations = answer.Citations, answer.Unsupplied, answer.EstimatedTokens, answer.InputTokenCount,
            result.Rebuilt, context = context.Text, baseline = baseline is null ? null : new { baseline.CitedIds, baseline.Answer },
        }, LabCorpus.Json), ct);
        Console.WriteLine($"Wrote {Rel(capture)}");
        return 0;
    }

    private static string Rel(string path) => Path.GetRelativePath(LabPaths.RepositoryRoot, path);
}

using System.Numerics.Tensors;
using System.Text.Json;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter10;

/// <summary>Recall@k against an exact cosine pass in C#, the reference for the vector index.</summary>
public static class RecallAtK
{
    /// <summary>The ids of the k stored vectors most similar to the query by exact cosine; ties by ordinal id.</summary>
    public static IReadOnlyList<string> ExactTopK(float[] query, IReadOnlyList<StoredVector> stored, int k) =>
        [.. stored.Select(s => (s.Id, Score: TensorPrimitives.CosineSimilarity(query, s.Vector)))
            .OrderByDescending(x => x.Score).ThenBy(x => x.Id, StringComparer.Ordinal)
            .Take(k).Select(x => x.Id)];

    /// <summary>|ANN top-k ∩ exact top-k| ÷ k (÷ the exact count when fewer than k vectors are stored).</summary>
    public static double Recall(IReadOnlyList<string> ann, IReadOnlyList<string> exact, int k)
    {
        if (exact.Count == 0) return 1.0;
        var truth = exact.Take(k).ToHashSet(StringComparer.Ordinal);
        return ann.Take(k).Count(truth.Contains) / (double)Math.Min(k, truth.Count);
    }

    /// <summary>The 1-based rank of <paramref name="id"/> by cosine to the query, or null when it isn't there.</summary>
    public static int? Rank(float[] query, IReadOnlyList<StoredVector> vectors, string id)
    {
        var order = ExactTopK(query, vectors, vectors.Count);
        var index = order.ToList().IndexOf(id);
        return index < 0 ? null : index + 1;
    }
}

/// <summary>The embed, recall and prefixes commands.</summary>
public static class EmbeddingLab
{
    public static string QueriesPath => Path.Combine(LabPaths.LabDirectory, "recall-queries.txt");

    // ---------------------------------------------------------------- embed

    public static async Task<int> EmbedAsync(IServiceProvider services, string? target, CancellationToken ct)
    {
        var targets = target switch
        {
            null => new[] { VectorTarget.Entities, VectorTarget.TextUnits },
            "entities" => [VectorTarget.Entities],
            "text-units" => [VectorTarget.TextUnits],
            _ => throw new LabUsageException($"--target must be entities or text-units, not '{target}'."),
        };
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        var options = services.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var inputs = services.GetRequiredService<EmbeddingInputs>();
        var batcher = services.GetRequiredService<EmbeddingBatcher>();
        var counter = services.GetRequiredService<TokenCounter>();
        var index = services.GetRequiredService<IVectorIndex>();

        using var server = new OllamaServer(atlas.Ollama.Endpoint);
        var version = await server.EnsureReachableAsync(ct);
        var served = OllamaServer.Short(await server.GetDigestAsync(options.Model, ct));
        try
        {
            EmbeddingDigestCheck.EnsureMatches(served, options);   // a re-pulled tag stops the stage here
        }
        catch (InvalidOperationException ex)
        {
            throw new LabUsageException(ex.Message);
        }

        await services.GetRequiredService<IGraphStore>().EnsureSchemaAsync(ct);
        await index.EnsureIndexesAsync(ct);
        var input = await LabGraph.LoadAsync(services.GetRequiredService<StructureAwareChunker>(), ct);
        var aliases = LabGraph.Aliases(input.Resolved);
        var space = options.Space;

        var setup = $"{Environment.MachineName} · Ollama {version} · {space} · {storage.Provider} · " +
                    $"cap {options.MaxInputTokens} tokens · batch {options.BatchSize} · atlas-corpus-v1.0 · {DateTimeOffset.Now:yyyy-MM-dd}";
        Console.WriteLine(setup);

        var results = new List<object>();
        var sampleTiktoken = 0L;
        long? sampleNomic = 0;
        foreach (var t in targets)
        {
            IReadOnlyList<(string Id, string Input)> items;
            try
            {
                items = t == VectorTarget.Entities
                    ? [.. input.Graph.Entities.Select(e => (e.Id, inputs.ForEntity(e, aliases.GetValueOrDefault(e.Id) ?? [])))]
                    : [.. input.Units.Select(u => (u.Id, inputs.ForTextUnit(u)))];
            }
            catch (InvalidOperationException ex)
            {
                throw new LabUsageException($"{t}: {ex.Message}");
            }

            var stored = await index.GetInputHashesAsync(t, space, ct);
            var pending = items.Where(i => stored.GetValueOrDefault(i.Id) != EmbeddingInputs.Hash(i.Input)).ToList();
            var vectors = await batcher.EmbedAsync([.. pending.Select(p => p.Input)], ct);
            try
            {
                await index.UpsertAsync(t, [.. pending.Select((p, i) =>
                    new VectorRecord(p.Id, vectors[i], space.ToString(), EmbeddingInputs.Hash(p.Input)))], ct);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("is missing", StringComparison.Ordinal))
            {
                throw new LabUsageException($"{ex.Message} Load the graph first: dotnet run --project chapters/Chapter09-Storing-the-Graph -- load");
            }

            // r_nomic: the embedder's own count (prompt_eval_count) over tiktoken's, on up to 16 inputs.
            var sample = (pending.Count > 0 ? pending : items).Take(16).Select(i => i.Input).ToList();
            var nomic = await server.EmbedTokenCountAsync(options.Model, sample, ct);
            var tiktoken = sample.Sum(counter.Count);
            sampleNomic = nomic is null || sampleNomic is null ? null : sampleNomic + nomic;
            sampleTiktoken += tiktoken;

            Console.WriteLine($"{t}: {items.Count} inputs, {items.Count - pending.Count} unchanged (skipped), {pending.Count} embedded; " +
                              $"longest input {items.Max(i => counter.Count(i.Input))} tokens");
            results.Add(new { target = t.ToString(), inputs = items.Count, skipped = items.Count - pending.Count, embedded = pending.Count });
        }

        double? ratio = sampleNomic is long n && sampleTiktoken > 0 ? (double)n / sampleTiktoken : null;
        Console.WriteLine(ratio is double r
            ? $"r_nomic = {r:F3} (prompt_eval_count {sampleNomic} / tiktoken {sampleTiktoken}). " +
              $"Cap at 2,048 ÷ r_nomic less 10%: about {2048 / r * 0.9:F0}; set Atlas:Embedding:MaxInputTokens from it."
            : "Ollama reported no prompt_eval_count, so r_nomic wasn't measured.");

        var path = Path.Combine(LabPaths.CapturesDirectory, $"embed-{storage.Provider.ToLowerInvariant()}.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { setup, results, rNomic = ratio }, LabCorpus.Json), ct);
        Console.WriteLine($"Wrote {Path.GetRelativePath(LabPaths.RepositoryRoot, path)}");
        return 0;
    }

    // ---------------------------------------------------------------- recall

    public static async Task<int> RecallAsync(IServiceProvider services, int queryCount, int k, CancellationToken ct)
    {
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        var options = services.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var inputs = services.GetRequiredService<EmbeddingInputs>();
        var batcher = services.GetRequiredService<EmbeddingBatcher>();
        var index = services.GetRequiredService<IVectorIndex>();
        var space = options.Space;

        var queries = (await File.ReadAllLinesAsync(QueriesPath, ct)).Where(l => l.Trim().Length > 0).ToList();
        if (queryCount > queries.Count)
            throw new LabUsageException($"--queries can't exceed the {queries.Count} queries in recall-queries.txt.");
        queries = queries.Take(queryCount).ToList();

        using (var server = new OllamaServer(atlas.Ollama.Endpoint))
            await server.EnsureReachableAsync(ct);

        await EmbeddingSpaceGuard.EnsureSingleSpaceAsync(index, VectorTarget.Entities, space, ct);
        var stored = await index.ReadVectorsAsync(VectorTarget.Entities, space, ct);
        if (stored.Count == 0)
            throw new LabUsageException($"No entity vectors in {space}. Run `embed --target entities` first.");

        var vectors = await batcher.EmbedAsync([.. queries.Select(inputs.ForQuery)], ct);
        var setting = storage.Provider == "Neo4j" ? $"queryNodes candidates {3 * k}" : "hnsw.ef_search 100";
        var setup = $"{Environment.MachineName} · {storage.Provider} ({setting}) · {space} · {stored.Count} entity vectors · " +
                    $"{queries.Count} queries · k {k} · atlas-corpus-v1.0 · {DateTimeOffset.Now:yyyy-MM-dd}";
        Console.WriteLine(setup);

        var rows = new List<(string Query, double Recall)>();
        for (int i = 0; i < queries.Count; i++)
        {
            var ann = (await index.SearchAsync(VectorTarget.Entities, vectors[i], k, space, ct)).Select(h => h.Id).ToList();
            var exact = RecallAtK.ExactTopK(vectors[i], stored, k);
            var recall = RecallAtK.Recall(ann, exact, k);
            rows.Add((queries[i], recall));
            Console.WriteLine($"  {recall,5:F2}  {queries[i]}  ->  {string.Join(", ", ann.Take(3))}");
        }

        var mean = rows.Average(r => r.Recall);
        var min = rows.Min(r => r.Recall);
        var below = rows.Count(r => r.Recall < 1.0);
        Console.WriteLine($"recall@{k}: mean {mean:F3}, lowest {min:F2}, {below} of {rows.Count} queries below 1.0");

        var path = Path.Combine(LabPaths.CapturesDirectory, $"recall-{storage.Provider.ToLowerInvariant()}.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            setup, k, mean, lowest = min, belowOne = below,
            queries = rows.Select(r => new { query = r.Query, recall = r.Recall }),
        }, LabCorpus.Json), ct);
        Console.WriteLine($"Wrote {Path.GetRelativePath(LabPaths.RepositoryRoot, path)}");
        return 0;
    }

    // ---------------------------------------------------------------- prefixes (in memory)

    public static async Task<int> PrefixesAsync(IServiceProvider services, IReadOnlyList<string> queries, CancellationToken ct)
    {
        if (queries.Count == 0) queries = ["pay-gw", "ROS", "route-opt"];
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        var inputs = services.GetRequiredService<EmbeddingInputs>();
        var batcher = services.GetRequiredService<EmbeddingBatcher>();
        using (var server = new OllamaServer(atlas.Ollama.Endpoint))
            await server.EnsureReachableAsync(ct);

        var (_, resolved) = await LabGraph.ReadResolvedAsync(ct);
        var entities = ResolvedGraphMapping.ToStorage(resolved, new HashSet<string>()).Entities;
        var aliases = LabGraph.Aliases(resolved);

        var prefixed = entities.Select(e => inputs.ForEntity(e, aliases.GetValueOrDefault(e.Id) ?? [])).ToList();
        var plain = prefixed.Select(p => p[EmbeddingInputs.DocumentPrefix.Length..]).ToList();
        var withPrefix = await batcher.EmbedAsync(prefixed, ct);
        var withoutPrefix = await batcher.EmbedAsync(plain, ct);
        var queriesWith = await batcher.EmbedAsync([.. queries.Select(inputs.ForQuery)], ct);
        var queriesWithout = await batcher.EmbedAsync([.. queries.Select(q => q.Trim())], ct);

        var stored = entities.Select((e, i) => new StoredVector(e.Id, withPrefix[i])).ToList();
        var storedPlain = entities.Select((e, i) => new StoredVector(e.Id, withoutPrefix[i])).ToList();

        Console.WriteLine($"Prefix ablation over {entities.Count} entities, ranked in memory by exact cosine (no store is touched).");
        Console.WriteLine($"{"Query",-12} {"Expected entity",-34} {"Rank with prefixes",18} {"Rank without",13}");
        var rows = new List<object>();
        for (int i = 0; i < queries.Count; i++)
        {
            var expected = resolved.Entities
                .Where(e => e.Names.Any(n => string.Equals(n.Trim(), queries[i].Trim(), StringComparison.OrdinalIgnoreCase))
                            || string.Equals(e.Name, queries[i].Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Id).Order(StringComparer.Ordinal).ToList();
            if (expected.Count == 0)
                Console.WriteLine($"{queries[i],-12} {"(no entity carries this name)",-34} top: {RecallAtK.ExactTopK(queriesWith[i], stored, 1).FirstOrDefault()}");
            foreach (var id in expected)
            {
                var with = RecallAtK.Rank(queriesWith[i], stored, id);
                var without = RecallAtK.Rank(queriesWithout[i], storedPlain, id);
                Console.WriteLine($"{queries[i],-12} {id,-34} {with,18} {without,13}");
                rows.Add(new { query = queries[i], entity = id, rankWithPrefixes = with, rankWithout = without });
            }
        }

        var path = Path.Combine(LabPaths.CapturesDirectory, "prefixes.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { entities = entities.Count, rows }, LabCorpus.Json), ct);
        Console.WriteLine($"Wrote {Path.GetRelativePath(LabPaths.RepositoryRoot, path)}");
        return 0;
    }
}

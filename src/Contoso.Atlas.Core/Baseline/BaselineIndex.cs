using CommunityToolkit.VectorData.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.VectorData;

namespace Contoso.Atlas.Core.Baseline;

/// <summary>
/// Atlas:Baseline (Chapter 17): the corpus the vector baseline embeds behind POST /api/ask/vector, and its k. The
/// baseline keeps Chapter 2's in-memory index, so it re-embeds the corpus once per process; Chapter 21 points it at
/// atlas-corpus v1.1.
/// </summary>
public sealed class BaselineOptions
{
    public string CorpusPath { get; set; } = "corpus/atlas-corpus-v1.0";
    public int TopK { get; set; } = 20;
}

public sealed record BaselineHit(string Id, string DocumentId, string Text, double? Score);

/// <summary>
/// Chapter 2's baseline as a service: on first use it loads the corpus with the plain-text extractor, splits it with
/// the naive chunker and embeds it into an in-memory collection; then it answers top-k searches with the
/// "search_query: " prefix. The prompt is baseline-answer@v1, unchanged.
/// </summary>
public sealed class BaselineIndex(NaiveChunker chunker, IEmbeddingGenerator<string, Embedding<float>> embedder,
    IOptions<BaselineOptions> options, string corpusDirectory, string template)
{
    private readonly VectorStore _store = new InMemoryVectorStore();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _built;

    public string Template => template;

    public string CorpusDirectory => corpusDirectory;

    public int Chunks { get; private set; }

    public async Task EnsureBuiltAsync(CancellationToken ct)
    {
        if (_built) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (_built) return;
            var documents = await PlainTextExtractor.LoadCorpusAsync(corpusDirectory, ct);
            var chunks = documents.SelectMany(d => chunker.Split(d.DocumentId, d.Text)).ToList();
            await new BaselineIndexer(_store, embedder).IndexAsync(chunks, ct);
            Chunks = chunks.Count;
            _built = true;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<BaselineHit>> SearchAsync(string question, int k, CancellationToken ct)
    {
        await EnsureBuiltAsync(ct);
        var collection = _store.GetCollection<string, ChunkRecord>("chunks");
        ReadOnlyMemory<float> query = await embedder.GenerateVectorAsync("search_query: " + question, cancellationToken: ct);
        var hits = new List<BaselineHit>();
        await foreach (var hit in collection.SearchAsync(query, top: k, cancellationToken: ct))
            hits.Add(new BaselineHit(hit.Record.Id, hit.Record.DocumentId, hit.Record.Text, hit.Score));
        return hits;
    }

    public int K => options.Value.TopK;
}

using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Parsing;

namespace Contoso.Atlas.Labs;

/// <summary>Parse (Chapter 5) and chunk (Chapter 6) a corpus, and draw seeded samples of text units across document types.</summary>
public static class LabUnits
{
    /// <summary>Parses the corpus and chunks every distinct document (duplicates are skipped).</summary>
    public static async Task<(CorpusParseRun Run, IReadOnlyList<TextUnit> Units)> ChunkCorpusAsync(
        string corpus, StructureAwareChunker chunker, CancellationToken ct)
    {
        var run = await new CorpusParser().ParseAsync(corpus, ct);
        return (run, [.. run.Distinct.SelectMany(chunker.Chunk)]);
    }

    /// <summary>
    /// A sample of <paramref name="count"/> units drawn with a fixed seed across all document types: each type's units
    /// are shuffled with the seed, then taken one type at a time in turn until the sample is full.
    /// </summary>
    public static IReadOnlyList<TextUnit> Sample(IEnumerable<TextUnit> units, int count, int seed)
    {
        var random = new Random(seed);
        var queues = units
            .GroupBy(u => LabCorpus.TypeOf(u.DocumentId))
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new Queue<TextUnit>(g.OrderBy(u => u.Id, StringComparer.Ordinal).OrderBy(_ => random.Next()).ToList()))
            .ToList();

        var sample = new List<TextUnit>(count);
        while (sample.Count < count && queues.Any(q => q.Count > 0))
        {
            foreach (var queue in queues.Where(q => q.Count > 0))
            {
                if (sample.Count == count) break;
                sample.Add(queue.Dequeue());
            }
        }
        return sample;
    }
}

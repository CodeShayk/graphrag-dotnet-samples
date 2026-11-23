using Contoso.Atlas.Core.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;

namespace Contoso.Atlas.Core.Baseline;

public sealed record BaselineChunk(string Id, string DocumentId, int Ordinal, string Text, int TokenCount);

public sealed class NaiveChunker(Tokenizer tokenizer, IOptions<AtlasOptions> options)
{
    public IEnumerable<BaselineChunk> Split(string documentId, string text)
    {
        int size = options.Value.Chunking.Size, overlap = options.Value.Chunking.Overlap;
        int start = 0, ordinal = 0;
        while (start < text.Length)
        {
            string rest = text[start..];
            int length = tokenizer.GetIndexByTokenCount(rest, size, out _, out int used);
            if (length == 0) break;
            string piece = rest[..length];
            yield return new BaselineChunk($"{documentId}#{ordinal}", documentId, ordinal++, piece, used);
            if (start + length >= text.Length) break;
            // Step back so the next window begins with this window's last `overlap` tokens.
            int back = tokenizer.GetIndexByTokenCountFromEnd(piece, overlap, out _, out _);
            start += Math.Max(back, 1);
        }
    }
}

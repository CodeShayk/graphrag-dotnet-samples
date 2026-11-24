using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Parsing;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Chunking;

/// <summary>
/// Cuts one document into text units: whole sections where they fit, then splits between blocks, and splits between
/// sentences only inside a block bigger than a unit. Tables stay whole up to the budget and split only between rows.
/// A unit never crosses a document, overlap is carried only after a sentence split, and every unit opens with a
/// context line (title and heading path).
/// </summary>
public sealed partial class StructureAwareChunker(TokenCounter counter, IOptions<AtlasOptions> options)
{
    public const string Version = "chunker@v1";

    private enum PieceKind { Context, Overlap, Prose, ProseContinuation, Table, TableRows }

    private sealed record Piece(string Text, int Tokens, PieceKind Kind,
        IReadOnlyList<string> SectionPath, bool StartsSection, int SectionTokens, int? Page,
        int? LastPage = null);

    public IReadOnlyList<TextUnit> Chunk(Document document)
    {
        var (size, overlap) = (options.Value.Chunking.Size, options.Value.Chunking.Overlap);
        var units = new List<TextUnit>();
        List<Piece> current = [];
        int used = 0;

        foreach (var piece in Pieces(document, size, overlap))
        {
            int room = size - ContextLine(document, piece.SectionPath).Tokens;
            bool overflows = used + piece.Tokens > size;
            bool sectionWouldSplit = piece.StartsSection
                && piece.SectionTokens <= room && used + piece.SectionTokens > size;

            if (current.Count == 0 || overflows || sectionWouldSplit)
            {
                if (current.Count > 0) units.Add(Emit(document, units.Count, current));
                current = OpenUnit(document, piece, previous: current, overlap);
                used = current.Sum(p => p.Tokens);
            }
            current.Add(piece);
            used += piece.Tokens;
        }
        if (current.Count > 0) units.Add(Emit(document, units.Count, current));
        return units;
    }

    // Walks the sections in order. Each section's first piece carries StartsSection and the section's total size.
    // Every block is measured against a fresh unit's room: the budget minus the context line.
    private IEnumerable<Piece> Pieces(Document document, int size, int overlap)
    {
        foreach (var section in document.Sections)
        {
            var path = section.HeadingPath;
            int budget = size - ContextLine(document, path).Tokens;
            var pieces = new List<Piece>();
            foreach (var block in section.Blocks)
            {
                if (block.Text.Length == 0) continue;
                if (block.Hidden && options.Value.Chunking.StripHiddenBlocks) continue;   // Chapter 20: hidden blocks never reach a unit
                pieces.AddRange(block.Kind == BlockKind.Table
                    ? TablePieces(block, path, budget)
                    : ProsePieces(block, path, budget, overlap));
            }
            if (pieces.Count == 0) continue;

            int total = pieces.Sum(p => p.Tokens);
            yield return pieces[0] with { StartsSection = true, SectionTokens = total };
            foreach (var piece in pieces.Skip(1)) yield return piece;
        }
    }

    // A prose block too large for one unit is split between sentences, leaving room for a context line and the
    // overlap; its later fragments are ProseContinuation, the only pieces that receive overlap.
    private IEnumerable<Piece> ProsePieces(Block block, IReadOnlyList<string> path, int budget, int overlap)
    {
        int total = counter.Count(block.Text) + 1;
        if (total <= budget)
        {
            yield return new Piece(block.Text, total, PieceKind.Prose, path, false, 0, block.Page, block.LastPage);
            yield break;
        }

        int limit = Math.Max(budget - overlap, 1);
        var fragment = new List<string>();
        int fragmentTokens = 0;
        var kind = PieceKind.Prose;
        foreach (var sentence in Sentences(block.Text, limit))
        {
            int tokens = counter.Count(sentence) + 1;
            if (fragmentTokens + tokens > limit && fragment.Count > 0)
            {
                var text = string.Join(' ', fragment);
                yield return new Piece(text, counter.Count(text) + 1, kind, path, false, 0, block.Page, block.LastPage);
                kind = PieceKind.ProseContinuation;
                fragment = [];
                fragmentTokens = 0;
            }
            fragment.Add(sentence);
            fragmentTokens += tokens;
        }
        if (fragment.Count > 0)
        {
            var text = string.Join(' ', fragment);
            yield return new Piece(text, counter.Count(text) + 1, kind, path, false, 0, block.Page, block.LastPage);
        }
    }

    // Sentences, and inside a sentence longer than the limit, runs of words that fit it.
    private IEnumerable<string> Sentences(string text, int limit)
    {
        foreach (var sentence in SentenceBoundary().Split(text).Select(s => s.Trim()).Where(s => s.Length > 0))
        {
            if (counter.Count(sentence) < limit) { yield return sentence; continue; }
            var words = new List<string>();
            foreach (var word in sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (words.Count > 0 && counter.Count(string.Join(' ', words) + " " + word) >= limit)
                {
                    yield return string.Join(' ', words);
                    words.Clear();
                }
                words.Add(word);
            }
            if (words.Count > 0) yield return string.Join(' ', words);
        }
    }

    [GeneratedRegex(@"(?<=[.!?])\s+(?=\S)|\n+")]
    private static partial Regex SentenceBoundary();

    private IEnumerable<Piece> TablePieces(Block table, IReadOnlyList<string> path, int budget)
    {
        int total = counter.Count(table.Text);
        if (total <= budget)
        {
            yield return new Piece(table.Text, total, PieceKind.Table, path, false, 0, table.Page, table.LastPage);
            yield break;
        }

        var group = new List<string>();
        int groupTokens = 0;
        foreach (var row in table.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int rowTokens = counter.Count(row) + 1;
            if (groupTokens + rowTokens > budget && group.Count > 0)
            {
                yield return RowGroup(group, groupTokens, path, table.Page, table.LastPage);
                group = [];
                groupTokens = 0;
            }
            group.Add(row);
            groupTokens += rowTokens;
        }
        if (group.Count > 0) yield return RowGroup(group, groupTokens, path, table.Page, table.LastPage);
    }

    private static Piece RowGroup(List<string> rows, int tokens, IReadOnlyList<string> path, int? page, int? lastPage) =>
        new(string.Join('\n', rows), tokens, PieceKind.TableRows, path, false, 0, page, lastPage);

    private Piece ContextLine(Document document, IReadOnlyList<string> path)
    {
        var text = UnitText.FormatContextLine(document.Title, path);
        return new Piece(text, counter.Count(text) + 1, PieceKind.Context, path, false, 0, null);
    }

    private List<Piece> OpenUnit(Document document, Piece next, List<Piece> previous, int overlap)
    {
        List<Piece> opened = [ContextLine(document, next.SectionPath)];

        // Overlap only where one prose block was split between sentences.
        // Whole paragraphs, sections, tables and new documents start clean.
        var last = previous.LastOrDefault();
        if (last is { Kind: PieceKind.Prose or PieceKind.ProseContinuation }
            && next is { Kind: PieceKind.ProseContinuation }
            && last.SectionPath.SequenceEqual(next.SectionPath))
        {
            opened.Add(TailSentences(last, overlap)); // Kind = Overlap, ≤ overlap tokens
        }
        return opened;
    }

    // The longest run of whole sentences from the end of the previous fragment that fits the overlap;
    // trailing words when even its last sentence doesn't fit.
    private Piece TailSentences(Piece last, int overlap)
    {
        var sentences = SentenceBoundary().Split(last.Text).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        var tail = new List<string>();
        for (var i = sentences.Count - 1; i >= 0; i--)
        {
            var candidate = string.Join(' ', [sentences[i], .. tail]);
            if (counter.Count(candidate) + 1 > overlap) break;
            tail.Insert(0, sentences[i]);
        }
        if (tail.Count == 0 && overlap > 1)
        {
            var words = last.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (var i = words.Length - 1; i >= 0; i--)
            {
                var candidate = string.Join(' ', words[i..]);
                if (counter.Count(candidate) + 1 > overlap) break;
                tail = [candidate];
            }
        }
        var text = string.Join(' ', tail);
        return new Piece(text, text.Length == 0 ? 0 : counter.Count(text) + 1, PieceKind.Overlap,
            last.SectionPath, false, 0, last.LastPage ?? last.Page);
    }

    private TextUnit Emit(Document document, int index, List<Piece> pieces)
    {
        pieces = [.. pieces.Where(p => p.Text.Length > 0)];
        string text = string.Join("\n\n", pieces.Select(p => p.Text));
        string hash = TextUnitId.ContentHash(text);
        var firstPages = pieces.Select(p => p.Page).OfType<int>().ToList();
        var lastPages = pieces.Select(p => p.LastPage ?? p.Page).OfType<int>().ToList();

        return new TextUnit(
            Id: TextUnitId.Create(document.Id, index, hash),
            DocumentId: document.Id,
            ChunkIndex: index,
            Text: text,
            ContentHash: hash,
            TokenCount: counter.Count(text),
            OverlapTokens: pieces.Where(p => p.Kind == PieceKind.Overlap).Sum(p => p.Tokens),
            SectionPaths: pieces.Where(p => p.Kind is not (PieceKind.Context or PieceKind.Overlap))
                                .Select(p => string.Join(" > ", p.SectionPath)).Distinct().ToList(),
            FirstPage: firstPages.Count > 0 ? firstPages.Min() : null,
            LastPage: lastPages.Count > 0 ? lastPages.Max() : null,
            AclGroup: document.AclGroup,
            ChunkerVersion: Version);
    }
}

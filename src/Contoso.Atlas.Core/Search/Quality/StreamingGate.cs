using System.Text;
using Contoso.Atlas.Core.Search.Routing;

namespace Contoso.Atlas.Core.Search.Quality;

/// <summary>One sentence's verdict from the streaming gate.</summary>
public sealed record SentenceVerdict(bool Kept, GateResult Result);

/// <summary>
/// Chapter 19: Listing 17.10's gate applied one sentence at a time, as the answer streams, with the counters summed
/// for the done event. It needs only the sentence's handles and the supplied context, which is fixed before
/// generation starts, so a sentence on the screen never has to be taken back.
/// </summary>
public sealed class StreamingGate(CitationGate gate)
{
    private int _kept, _unsupplied, _unsupported, _unanchored, _uncited;

    public SentenceVerdict CheckSentence(string sentence, IReadOnlyDictionary<string, string> supplied)
    {
        var r = gate.Check([sentence], supplied);
        _kept += r.Kept.Count;
        _unsupplied += r.Unsupplied;
        _unsupported += r.Unsupported;
        _unanchored += r.Unanchored;
        _uncited += r.Uncited;
        return new SentenceVerdict(r.Kept.Count == 1, r);
    }

    public GateCounters Counts => new(_kept, _unsupplied, _unsupported, _unanchored, _uncited);
}

/// <summary>
/// Collects streamed text and releases whole sentences: after ., ! or ? and whitespace, or at a line break, once the
/// next visible character has arrived and isn't '[' (a citation written after the full stop stays with its sentence).
/// </summary>
public sealed class SentenceBuffer
{
    private readonly StringBuilder _text = new();

    public IEnumerable<string> Append(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        _text.Append(text);
        var s = _text.ToString();
        int cut = -1;
        for (int i = 0; i < s.Length; i++)
        {
            bool boundary = s[i] == '\n' || s[i] is '.' or '!' or '?' && i + 1 < s.Length && char.IsWhiteSpace(s[i + 1]);
            if (!boundary) continue;
            int next = i + 1;
            while (next < s.Length && char.IsWhiteSpace(s[next])) next++;
            if (next >= s.Length) break;                      // wait for the next visible character
            if (s[next] == '[') continue;                     // "directly. [R2]": the handle belongs to this sentence
            cut = next;
        }
        if (cut < 0) return [];
        _text.Remove(0, cut);
        return Sentences.Split(s[..cut]);
    }

    /// <summary>The final partial sentence, if any.</summary>
    public IEnumerable<string> Flush()
    {
        var rest = _text.ToString();
        _text.Clear();
        return Sentences.Split(rest);
    }
}

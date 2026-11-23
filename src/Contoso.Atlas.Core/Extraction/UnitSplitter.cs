using Contoso.Atlas.Core.Chunking;

namespace Contoso.Atlas.Core.Extraction;

/// <summary>
/// Halves a unit's text for a retry with less input: the cut falls at the block or table-row boundary nearest the
/// middle of the body (a space when the body has no line break), and both halves repeat the context line.
/// </summary>
public static class UnitSplitter
{
    public static IReadOnlyList<string> Halve(string unitText)
    {
        var context = UnitText.ContextLine(unitText);
        var body = UnitText.Body(unitText);
        var middle = body.Length / 2;

        var cut = Nearest(body, middle, '\n');
        if (cut <= 0 || cut >= body.Length - 1) cut = Nearest(body, middle, ' ');
        if (cut <= 0 || cut >= body.Length - 1) cut = middle;

        var first = body[..cut].Trim('\n', ' ');
        var second = body[cut..].Trim('\n', ' ');
        return [$"{context}\n\n{first}", $"{context}\n\n{second}"];
    }

    private static int Nearest(string text, int middle, char separator)
    {
        int best = -1;
        for (var i = text.IndexOf(separator); i >= 0; i = text.IndexOf(separator, i + 1))
            if (best < 0 || Math.Abs(i - middle) < Math.Abs(best - middle)) best = i;
        return best;
    }
}

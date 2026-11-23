namespace Contoso.Atlas.Core.Parsing;

public static class NearDuplicates
{
    public static HashSet<string> Shingles(string text, int size)
    {
        var words = text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var shingles = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + size <= words.Length; i++)
            shingles.Add(string.Join(' ', words, i, size));
        return shingles;
    }

    public static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var shared = a.Count(b.Contains);
        return (double)shared / (a.Count + b.Count - shared);
    }
}

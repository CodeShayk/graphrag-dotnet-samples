using System.Globalization;

namespace Contoso.Atlas.Core.Communities;

/// <summary>Community ids such as c3, c3.1 and c3.1.0: the number of dots is the level.</summary>
public static class CommunityIds
{
    public static int LevelOf(string id) => id.Count(ch => ch == '.');

    /// <summary>Orders ids by their numeric segments, so c2 comes before c10 and c3 before c3.0.</summary>
    public static IComparer<string> NaturalOrder { get; } = Comparer<string>.Create((a, b) =>
    {
        var x = Segments(a);
        var y = Segments(b);
        for (int i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            int c = x[i].CompareTo(y[i]);
            if (c != 0) return c;
        }
        return x.Length != y.Length ? x.Length.CompareTo(y.Length) : string.CompareOrdinal(a, b);
    });

    private static long[] Segments(string id) =>
        [.. id.TrimStart('c').Split('.').Select(s => long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : long.MaxValue)];
}

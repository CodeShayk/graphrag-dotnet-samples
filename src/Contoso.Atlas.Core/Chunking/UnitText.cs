namespace Contoso.Atlas.Core.Chunking;

/// <summary>
/// A text unit's text opens with one context line (document title and the heading path of its first section),
/// followed by a blank line and the body. Chapter 7's prompt puts the two in separate tags.
/// </summary>
public static class UnitText
{
    /// <summary>"RefundWorker runbook: Dependencies"; just the title for a document's root section.</summary>
    public static string FormatContextLine(string title, IReadOnlyList<string> headingPath)
    {
        var line = headingPath.Count == 0 ? title : $"{title}: {string.Join(" > ", headingPath)}";
        return line.ReplaceLineEndings(" ").Trim();
    }

    /// <summary>The first (context) line of a unit's text.</summary>
    public static string ContextLine(string unitText)
    {
        var end = unitText.IndexOf('\n');
        return end < 0 ? unitText : unitText[..end];
    }

    /// <summary>The unit's text after its context line.</summary>
    public static string Body(string unitText)
    {
        var end = unitText.IndexOf('\n');
        return end < 0 ? "" : unitText[(end + 1)..].TrimStart('\n');
    }
}

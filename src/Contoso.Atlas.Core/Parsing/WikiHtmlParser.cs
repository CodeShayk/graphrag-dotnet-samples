using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Contoso.Atlas.Core.Parsing;

/// <summary>
/// Wiki HTML exports. Page-level navigation, header, footer, sidebar and breadcrumbs are removed (Listing 5.7);
/// hidden elements stay in the model as blocks with Hidden = true and raise an html.hidden-text finding that
/// records a length and a CSS path, never the text. h1-h6, p, ul/ol, pre and table map to the document model.
/// </summary>
public sealed partial class WikiHtmlParser : IDocumentParser
{
    private const string HiddenMarker = "data-atlas-hidden";

    private static readonly HtmlParser Parser = new();

    private static readonly string BoilerplateSelector =
        "script, style, noscript, template, body > nav, body > header, body > footer, body > aside, .breadcrumbs, #wiki-sidebar";

    public bool CanParse(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".html" or ".htm";

    public async Task<ParseResult> ParseAsync(Stream source, string path, CancellationToken cancellationToken)
    {
        using var page = await Parser.ParseDocumentAsync(source, cancellationToken);   // decodes the declared charset
        var warnings = Clean(page);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Meta(page, "wiki-page-id") is { } pageId) metadata["wikiPageId"] = pageId;
        if (Meta(page, "last-modified") is { } modified) metadata["lastModified"] = modified;

        var root = page.QuerySelector("main > article") ?? page.QuerySelector("article") ?? page.Body;
        var titleElement = root?.QuerySelector("h1");
        var title = titleElement is not null ? Collapse(titleElement.TextContent)
            : TitleWithoutSite(page.Title) ?? Path.GetFileNameWithoutExtension(path);

        var walker = new Walker(titleElement);
        if (root is not null) walker.Visit(root, hidden: false);
        walker.Flush();

        var sourceDate = (metadata.GetValueOrDefault("lastModified") is { } lm ? SourceDates.Parse(lm) : null)
                         ?? SourceDates.FirstIsoDate(string.Join('\n', walker.Sections.SelectMany(s => s.Blocks).Select(b => b.Text)));
        return new ParseResult(title, sourceDate, walker.Sections, metadata, warnings);
    }

    private static List<ParseWarning> Clean(IDocument page)
    {
        var warnings = new List<ParseWarning>();
        foreach (var element in page.QuerySelectorAll(BoilerplateSelector).ToList())
            element.Remove();

        foreach (var element in page.QuerySelectorAll("[hidden], [style]"))
        {
            if (!element.HasAttribute("hidden") && !HiddenStyle().IsMatch(element.GetAttribute("style") ?? ""))
                continue;
            element.SetAttribute(HiddenMarker, "true");      // blocks below get Hidden = true
            warnings.Add(new("html.hidden-text",
                $"{element.TextContent.Trim().Length} characters of hidden text",
                Location: CssPath(element)));
        }
        return warnings;
    }

    [GeneratedRegex(@"display\s*:\s*none|visibility\s*:\s*hidden|font-size\s*:\s*0+(\.0+)?(px|pt|em|rem|%)?\s*(;|!|$)", RegexOptions.IgnoreCase)]
    private static partial Regex HiddenStyle();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static string Collapse(string text) => Whitespace().Replace(text, " ").Trim();

    private static string? Meta(IDocument page, string name) =>
        page.QuerySelector($"meta[name='{name}']")?.GetAttribute("content")?.Trim();

    private static string? TitleWithoutSite(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var dash = title.LastIndexOf(" - ", StringComparison.Ordinal);
        return (dash > 0 ? title[..dash] : title).Trim();
    }

    /// <summary>A CSS path such as "main > article > p:nth-of-type(3)", so a finding can be located without quoting it.</summary>
    private static string CssPath(IElement element)
    {
        var parts = new List<string>();
        for (var current = element; current is not null && current.LocalName != "html"; current = current.ParentElement)
        {
            var name = current.LocalName;
            if (current.ParentElement is { } parent && current.LocalName is not ("body" or "main"))
            {
                var index = parent.Children.Where(c => c.LocalName == name).ToList().IndexOf(current) + 1;
                name += $":nth-of-type({index})";
            }
            parts.Insert(0, name);
        }
        return string.Join(" > ", parts);
    }

    private sealed class Walker(IElement? titleElement)
    {
        private readonly List<string> _headingPath = [];
        private readonly List<int> _levels = [];
        private readonly List<Block> _blocks = [];

        public List<Section> Sections { get; } = [];

        public void Visit(IElement element, bool hidden)
        {
            hidden |= element.HasAttribute(HiddenMarker);
            switch (element.LocalName)
            {
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                    if (element == titleElement) return;                       // the title, not a section
                    Heading(element.LocalName[1] - '0', Collapse(element.TextContent));
                    return;
                case "p":
                    Add(BlockKind.Paragraph, Collapse(element.TextContent), hidden);
                    return;
                case "ul" or "ol":
                    Add(BlockKind.List, ListText(element, depth: 0), hidden);
                    return;
                case "pre":
                    Add(BlockKind.Code, element.TextContent.Trim('\n'), hidden);
                    return;
                case "table":
                    Add(BlockKind.Table, TableText(element), hidden);
                    return;
                default:
                    foreach (var child in element.Children)
                        Visit(child, hidden);
                    return;
            }
        }

        public void Flush()
        {
            if (_blocks.Count == 0) return;
            Sections.Add(new Section([.. _headingPath], [.. _blocks]));
            _blocks.Clear();
        }

        private void Heading(int level, string text)
        {
            Flush();
            while (_levels.Count > 0 && _levels[^1] >= level)
            {
                _levels.RemoveAt(_levels.Count - 1);
                _headingPath.RemoveAt(_headingPath.Count - 1);
            }
            _levels.Add(level);
            _headingPath.Add(text);
        }

        private void Add(BlockKind kind, string text, bool hidden)
        {
            if (text.Length > 0) _blocks.Add(new Block(kind, text, Hidden: hidden));
        }

        private static string ListText(IElement list, int depth)
        {
            var lines = new List<string>();
            var marker = list.LocalName == "ol" ? 1 : 0;
            foreach (var item in list.Children.Where(c => c.LocalName == "li"))
            {
                var own = string.Concat(item.ChildNodes.Where(n => n is not IElement { LocalName: "ul" or "ol" }).Select(n => n.TextContent));
                var bullet = marker > 0 ? $"{marker++}." : "-";
                lines.Add($"{new string(' ', depth * 2)}{bullet} {Collapse(own)}");
                foreach (var nested in item.Children.Where(c => c.LocalName is "ul" or "ol"))
                    lines.Add(ListText(nested, depth + 1));
            }
            return string.Join('\n', lines);
        }

        private static string TableText(IElement table)
        {
            var rows = table.QuerySelectorAll("tr")
                .Select(tr => (IReadOnlyList<string>)[.. tr.Children.Where(c => c.LocalName is "th" or "td").Select(c => Collapse(c.TextContent))])
                .Where(r => r.Count > 0)
                .ToList();
            return TableRows.Serialize(rows);
        }
    }
}

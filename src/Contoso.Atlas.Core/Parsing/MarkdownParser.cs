using Markdig;
using Markdig.Extensions.Yaml;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Contoso.Atlas.Core.Parsing;

/// <summary>
/// Markdown postmortems, ADRs (with YAML front matter) and Markdown handoff notes. The document's first level-1
/// heading is its title, so heading paths start below it: a postmortem's root-cause section is ["Root cause"].
/// </summary>
public sealed class MarkdownParser : IDocumentParser
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseYamlFrontMatter()
        .UsePipeTables()
        .Build();

    public bool CanParse(string path) => Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase);

    public async Task<ParseResult> ParseAsync(Stream source, string path, CancellationToken cancellationToken)
    {
        var (text, decodeWarnings) = await TextDecoder.DecodeAsync(source, cancellationToken);
        var warnings = decodeWarnings.ToList();
        var markdown = Markdown.Parse(text, Pipeline);
        var sections = new List<Section>();
        var headingPath = new List<string>();
        var levels = new List<int>();                // the level of each entry in headingPath
        var blocks = new List<Block>();
        var frontMatter = new Dictionary<string, string>();
        var titleHeading = markdown.OfType<HeadingBlock>().FirstOrDefault() is { Level: 1 } first ? first : null;

        foreach (var node in markdown)
        {
            switch (node)
            {
                case YamlFrontMatterBlock yaml:
                    frontMatter = FrontMatter.Read(yaml.Lines.ToString());
                    break;
                case HeadingBlock heading when heading == titleHeading:
                    break;                                                  // the title, not a section
                case HeadingBlock heading:
                    Flush(sections, headingPath, blocks);
                    while (levels.Count > 0 && levels[^1] >= heading.Level)   // siblings and deeper
                    {
                        levels.RemoveAt(levels.Count - 1);
                        headingPath.RemoveAt(headingPath.Count - 1);
                    }
                    levels.Add(heading.Level);
                    headingPath.Add(InlineText(heading.Inline));
                    break;
                case Markdig.Extensions.Tables.Table table:
                    blocks.Add(new(BlockKind.Table, TableRows.FromMarkdig(table)));
                    break;
                case CodeBlock code:                                        // fenced or indented
                    blocks.Add(new(BlockKind.Code, code.Lines.ToString()));
                    break;
                case ListBlock list:
                    blocks.Add(new(BlockKind.List, text.Substring(list.Span.Start, list.Span.Length).TrimEnd()));
                    break;
                case ParagraphBlock paragraph:
                    blocks.Add(new(BlockKind.Paragraph, InlineText(paragraph.Inline)));
                    break;
                case QuoteBlock or HtmlBlock:
                    blocks.Add(new(BlockKind.Paragraph, text.Substring(node.Span.Start, node.Span.Length).Trim()));
                    break;
            }
        }
        Flush(sections, headingPath, blocks);

        // Title, status block and source date from frontMatter.
        var corpusId = Path.GetFileNameWithoutExtension(path);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        var title = frontMatter.GetValueOrDefault("title") is { Length: > 0 } fm ? fm
            : titleHeading is not null ? InlineText(titleHeading.Inline)
            : corpusId;

        DateOnly? sourceDate;
        if (frontMatter.Count > 0)
        {
            sourceDate = frontMatter.GetValueOrDefault("date") is { Length: > 0 } d ? SourceDates.Parse(d) : null;
            if (frontMatter.TryGetValue("status", out var rawStatus))
                AddStatusLine(sections, frontMatter, rawStatus, sourceDate, metadata, warnings);
            foreach (var (key, value) in frontMatter)
                if (value.Length > 0) metadata.TryAdd(key, value);
        }
        else
        {
            var allText = string.Join('\n', sections.SelectMany(s => s.Blocks).Select(b => b.Text));
            sourceDate = corpusId.StartsWith("HO-", StringComparison.Ordinal)
                ? SourceDates.ForHandoff(corpusId, allText)
                : SourceDates.Labelled(allText);
        }

        return new ParseResult(title, sourceDate, sections, metadata, warnings);
    }

    // The canonical status, the successor and the date go into the text, so extraction reads them and they are hashed.
    private static void AddStatusLine(List<Section> sections, Dictionary<string, string> frontMatter, string rawStatus,
        DateOnly? date, Dictionary<string, string> metadata, List<ParseWarning> warnings)
    {
        var (status, warning) = AdrStatus.Map(rawStatus);
        var successor = frontMatter.GetValueOrDefault("superseded_by") ?? "";
        var line = $"Status: {status}{(successor.Length > 0 ? $" by {successor}" : "")}."
                   + (date is { } d ? $" Date: {d:yyyy-MM-dd}." : "");

        var block = new Block(BlockKind.Paragraph, line);
        if (sections.Count > 0 && sections[0].HeadingPath.Count == 0)
            sections[0] = sections[0] with { Blocks = [block, .. sections[0].Blocks] };
        else
            sections.Insert(0, new Section([], [block]));      // no text before the first heading: a root section

        metadata["status"] = status;
        metadata["statusOriginal"] = rawStatus;
        if (warning is not null) warnings.Add(warning);
    }

    private static void Flush(List<Section> sections, List<string> headingPath, List<Block> blocks)
    {
        if (blocks.Count == 0) return;
        sections.Add(new Section([.. headingPath], [.. blocks]));
        blocks.Clear();
    }

    internal static string InlineText(ContainerInline? inline) =>
        inline is null ? "" : string.Concat(inline.Descendants<LeafInline>().Select(leaf => leaf switch
        {
            LiteralInline literal => literal.Content.ToString(),
            CodeInline code => code.Content,
            LineBreakInline => "\n",
            _ => ""
        }));
}

using System.Security.Cryptography;
using System.Text;

namespace Contoso.Atlas.Core.Parsing;

public sealed class DocumentBuilder(IReadOnlyDictionary<string, string> aclManifest)
{
    public const string Restricted = "fin-eng-restricted";
    public const string NormalizerVersion = "norm-v2";   // Chapter 20: hidden blocks leave the content hash

    public (Document Document, IReadOnlyList<ParseWarning> Warnings) Build(
        string sourcePath, SourceFormat format, ParseResult parsed)
    {
        var corpusId = Path.GetFileNameWithoutExtension(sourcePath);    // ADR-0051
        var warnings = parsed.Warnings.ToList();

        if (!aclManifest.TryGetValue(corpusId, out var acl))
        {
            acl = Restricted;                                            // fail closed
            warnings.Add(new("acl.missing", $"{corpusId} absent from the ACL manifest"));
        }
        if (parsed.SourceDate is null)
            warnings.Add(new("date.missing", "No source date in front matter or text"));

        var sections = TextNormalizer.Normalize(parsed.Sections, format);
        var document = new Document($"DOC-{corpusId}", sourcePath, format, parsed.Title,
            parsed.SourceDate, acl, Hash(sections), sections, parsed.Metadata);
        return (document, warnings);
    }

    public static string Hash(IReadOnlyList<Section> sections)
    {
        var canonical = new StringBuilder();
        canonical.Append(NormalizerVersion).Append('\n');
        foreach (var section in sections)
        {
            canonical.Append(string.Join(" > ", section.HeadingPath)).Append('\n');
            foreach (var block in section.Blocks.Where(b => !b.Hidden))   // Chapter 20: hidden blocks leave the hash
                canonical.Append(block.Kind).Append(':').Append(block.Text).Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }
}

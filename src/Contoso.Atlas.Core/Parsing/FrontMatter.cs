using YamlDotNet.Serialization;

namespace Contoso.Atlas.Core.Parsing;

/// <summary>Reads YAML front matter (an ADR's id, title, status, date, superseded_by) as a flat dictionary of strings.</summary>
public static class FrontMatter
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder().Build();

    public static Dictionary<string, string> Read(string yaml)
    {
        // Markdig's block text may or may not carry the --- delimiters, depending on the version; drop them if present.
        var body = string.Join('\n', yaml.ReplaceLineEndings("\n").Split('\n')
            .Where(line => line.Trim() != "---"));
        var values = Deserializer.Deserialize<Dictionary<string, string?>>(body) ?? [];
        return values.ToDictionary(kv => kv.Key, kv => kv.Value?.Trim() ?? "", StringComparer.OrdinalIgnoreCase);
    }
}

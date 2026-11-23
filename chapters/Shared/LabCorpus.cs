using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Contoso.Atlas.Labs;

/// <summary>Document types by corpus-id prefix, and the JSON settings every lab capture uses (camelCase, indented).</summary>
public static class LabCorpus
{
    public static readonly string[] Types = ["ADR", "Contract", "Handoff note", "Postmortem", "Runbook", "Wiki page"];

    /// <summary>The document type of a corpus id or an Atlas document id: DOC-PM-2025-004 -> Postmortem.</summary>
    public static string TypeOf(string id)
    {
        var corpusId = id.StartsWith("DOC-", StringComparison.Ordinal) ? id[4..] : id;
        return corpusId switch
        {
            _ when corpusId.StartsWith("PM-", StringComparison.Ordinal) => "Postmortem",
            _ when corpusId.StartsWith("ADR-", StringComparison.Ordinal) => "ADR",
            _ when corpusId.StartsWith("RB-", StringComparison.Ordinal) => "Runbook",
            _ when corpusId.StartsWith("WIKI-", StringComparison.Ordinal) => "Wiki page",
            _ when corpusId.StartsWith("HO-", StringComparison.Ordinal) => "Handoff note",
            _ when corpusId.StartsWith("CTR-", StringComparison.Ordinal) => "Contract",
            _ => "Other",
        };
    }

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>One JSON object per line, for captures later labs stream back in.</summary>
    public static JsonSerializerOptions JsonLines { get; } = new(Json) { WriteIndented = false };
}

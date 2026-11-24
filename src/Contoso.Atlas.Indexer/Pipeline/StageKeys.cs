using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>
/// Table 13.1's keys: each is a hash of everything the stage's output depends on. Item keys start with the item's id
/// (DOC-… or a text-unit id), so the erasure cascade can find every output a document produced.
/// </summary>
public static class StageKeys
{
    /// <summary>The tokenizer every token count in a unit comes from (Chapter 6).</summary>
    public const string Tokenizer = "o200k_base";

    public static string Parse(string documentId, string rawSha256, string aclGroup, string normalizer) =>
        $"{documentId}-{Hash(documentId, rawSha256, aclGroup, normalizer)}";

    public static string Chunk(Document document, RunKeyInputs v) =>
        $"{document.Id}-{Hash(document.Id, document.ContentHash, document.AclGroup, v.Run.Chunker,
            v.Setting("Atlas:Chunking:Size"), v.Setting("Atlas:Chunking:Overlap"), Tokenizer,
            v.Setting("Atlas:Chunking:StripHiddenBlocks"))}";   // Chapter 20: toggling the strip re-chunks

    public static string Extraction(TextUnit unit, RunKeyInputs v) =>
        $"{unit.Id}-{Hash(unit.Id, unit.ChunkerVersion, v.Prompt("extraction"), v.Prompt("gleaning"),
            v.Prompt("continuation"), v.Prompt("claims"), v.Setting("Atlas:Extraction:Gleanings"),
            v.Run.ChatModel, v.Run.ChatDigest, ExtractionOptionsHash(v))}";

    /// <summary>num_ctx, temperature and seed of the extraction client: the options part of every indexing chat key.</summary>
    public static string ExtractionOptionsHash(RunKeyInputs v) =>
        Hash(v.Setting("Atlas:Llm:extraction:NumCtx"), v.Setting("Atlas:Llm:extraction:Temperature"),
             v.Setting("Atlas:Llm:extraction:Seed"));

    public static string Resolve(IEnumerable<string> extractionKeys, string aliasFileSha256, RunKeyInputs v) =>
        Hash([.. extractionKeys.Order(StringComparer.Ordinal), aliasFileSha256,
              v.Setting("Atlas:Resolution:High"), v.Setting("Atlas:Resolution:Low"),
              v.Setting("Atlas:Resolution:HomonymCutoff"), v.Setting("Atlas:Resolution:NearestNeighbours"),
              v.Prompt("adjudication"), v.Prompt("summarize-descriptions"),
              v.Run.ChatDigest, v.Run.EmbeddingModel, v.Run.EmbeddingDigest, ExtractionOptionsHash(v)]);

    public static string Cluster(IEnumerable<GraphRelationship> relationships, RunKeyInputs v, string detector) =>
        Hash([.. relationships.Select(r => $"{r.SourceId}|{r.TargetId}|{r.Kind}|{r.Weight.ToString("R", CultureInfo.InvariantCulture)}")
                  .Order(StringComparer.Ordinal),
              v.Setting("Atlas:Clustering:MaxClusterSize"), v.Setting("Atlas:Clustering:Seed"),
              v.Setting("Atlas:Clustering:Resolution"), v.Setting("Atlas:Clustering:Theta"),
              v.Setting("Atlas:Clustering:ExcludedEntityIds"), v.Setting("Atlas:Clustering:DownWeightedEntityIds"),
              v.Setting("Atlas:Clustering:DownWeightFactor"), detector, v.Run.Gds ?? ""]);

    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Hash(params IEnumerable<string> parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))))[..32];
}

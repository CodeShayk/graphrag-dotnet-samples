using Contoso.Atlas.Core.Parsing;

namespace Contoso.Atlas.Indexer.Pipeline;

public sealed record CorpusDiff(IReadOnlyList<Document> Added, IReadOnlyList<Document> Changed,
                                IReadOnlyList<string> AclChanged, IReadOnlyList<string> Deleted,
                                int Unchanged)
{
    public static CorpusDiff Compare(IReadOnlyDictionary<string, DocumentFingerprint> previous,
                                     IReadOnlyList<Document> current)
    {
        List<Document> added = [], changed = [];
        List<string> aclChanged = [];
        int unchanged = 0;
        foreach (Document doc in current)
        {
            if (!previous.TryGetValue(doc.Id, out DocumentFingerprint? before)) added.Add(doc);
            else if (before.ContentHash != doc.ContentHash || before.AclGroup != doc.AclGroup)
            {
                changed.Add(doc);
                if (before.AclGroup != doc.AclGroup) aclChanged.Add(doc.Id);
            }
            else unchanged++;
        }
        var currentIds = current.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        List<string> deleted = [.. previous.Keys.Where(id => !currentIds.Contains(id))
                                                 .Order(StringComparer.Ordinal)];
        return new CorpusDiff(added, changed, aclChanged, deleted, unchanged);
    }

    /// <summary>The manifest a run record keeps: each DOC- id with its content hash and ACL group.</summary>
    public static Dictionary<string, DocumentFingerprint> Manifest(IEnumerable<Document> documents) =>
        documents.ToDictionary(d => d.Id, d => new DocumentFingerprint(d.ContentHash, d.AclGroup), StringComparer.Ordinal);
}

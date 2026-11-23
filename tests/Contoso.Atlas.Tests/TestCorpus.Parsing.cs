using Contoso.Atlas.Core.Parsing;

namespace Contoso.Atlas.Tests;

// Chapter 5: parse one corpus document (or the whole sample) the way the indexer does.
public static partial class TestCorpus
{
    private static readonly SemaphoreSlim RunLock = new(1, 1);
    private static CorpusParseRun? _run;

    /// <summary>Parses the document with this corpus id and builds it against the corpus's acl.json.</summary>
    public static async Task<Document> ParseAsync(string corpusId, CancellationToken cancellationToken)
    {
        var builder = new DocumentBuilder(CorpusParser.LoadAclManifest(Root));
        var (document, _) = await CorpusParser.ParseFileAsync(Root, PathOf(corpusId), builder, cancellationToken);
        return document;
    }

    /// <summary>The whole sample parsed once per test run (duplicates marked), shared by the tests that need it.</summary>
    public static async Task<CorpusParseRun> ParseCorpusAsync(CancellationToken cancellationToken)
    {
        await RunLock.WaitAsync(cancellationToken);
        try
        {
            return _run ??= await new CorpusParser().ParseAsync(Root, cancellationToken);
        }
        finally
        {
            RunLock.Release();
        }
    }
}

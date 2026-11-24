namespace Contoso.Atlas.Core.Llm;

/// <summary>
/// The id a stage is working on (a text-unit id or a community id) for the duration of its model calls. The file
/// cache records every key it reads or writes under the current scope, so everything a deleted document produced can
/// be evicted by unit id (Section 13.5). The value flows with the async calls of one item, so parallel items keep
/// their own scopes.
/// </summary>
public static class CacheScope
{
    private static readonly AsyncLocal<string?> Scope = new();

    public static string? Current => Scope.Value;

    /// <summary>
    /// Chapter 20: the scope summarization runs under, one per entity id or relationship key ("source|target|kind"):
    /// "summary-" and the first 16 hex characters of the key's SHA-256, a safe file name. Erasure evicts the summary
    /// scopes of everything an erased text unit supported, so a summary that restated the document goes too.
    /// </summary>
    public static string Summary(string entityIdOrRelationshipKey) =>
        "summary-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(entityIdOrRelationshipKey)))[..16];

    public static IDisposable Begin(string scope)
    {
        var previous = Scope.Value;
        Scope.Value = scope;
        return new Restore(previous);
    }

    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => Scope.Value = previous;
    }
}

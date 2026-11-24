using System.Security.Claims;
using Contoso.Atlas.Core.Search.Local;

namespace Contoso.Atlas.Core.Search;

/// <summary>
/// The ACL groups a caller holds (Bible §7: eng-all and fin-eng-restricted). An operator holds both. The groups come
/// from "groups" claims on the authenticated principal (Chapter 19) or from a lab's test user.
/// </summary>
public sealed record AccessScope(IReadOnlySet<string> Groups)
{
    public const string GroupClaim = "groups";

    public static AccessScope Operator { get; } = new(AccessScopes.Operator);

    public static AccessScope EngAll { get; } = new(new HashSet<string>(StringComparer.Ordinal) { AccessScopes.EngAll });

    public bool IsOperator => Groups.Contains(AccessScopes.EngAll) && Groups.Contains(AccessScopes.Restricted);

    private static readonly AsyncLocal<AccessScope?> Ambient = new();

    /// <summary>
    /// Chapter 20: the caller's scope while a question is answered, for the steps that take no scope parameter
    /// (global search's reports, DRIFT's primer and local steps). Null outside a question: those steps then act as an
    /// operator, as before Chapter 20.
    /// </summary>
    public static AccessScope? Current => Ambient.Value;

    public static IDisposable Use(AccessScope scope)
    {
        var previous = Ambient.Value;
        Ambient.Value = scope;
        return new Restore(previous);
    }

    private sealed class Restore(AccessScope? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }

    public static AccessScope Of(params string[] groups) => new(groups.ToHashSet(StringComparer.Ordinal));

    /// <summary>The eng-all and fin-eng-restricted group claims of an authenticated principal; nothing else counts.</summary>
    public static AccessScope From(ClaimsPrincipal user) => new(
        user.Identity?.IsAuthenticated == true
            ? user.FindAll(GroupClaim).Select(c => c.Value)
                  .Where(g => g is AccessScopes.EngAll or AccessScopes.Restricted).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal));

    public override string ToString() => Groups.Count == 0 ? "(none)" : string.Join(",", Groups.Order(StringComparer.Ordinal));
}

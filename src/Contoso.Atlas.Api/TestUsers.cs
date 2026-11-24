using System.Security.Claims;
using System.Text.Encodings.Web;
using Contoso.Atlas.Core.Search;
using Contoso.Atlas.Core.Search.Local;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Api;

/// <summary>
/// Chapter 19: the development authentication scheme. A request names a test user in the X-Atlas-User header and gets
/// that user's group claims. Outside the Development environment the scheme authenticates nobody, so every ask
/// endpoint answers 401 until you put a real scheme (your identity provider) in its place.
/// </summary>
public static class TestUsers
{
    public const string Scheme = "AtlasDevelopment";
    public const string Header = "X-Atlas-User";

    /// <summary>Samir holds only eng-all; Priya, Tomás, Leah and Grace hold both groups (operators).</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Groups { get; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
    {
        ["samir"] = [AccessScopes.EngAll],
        ["priya"] = [AccessScopes.EngAll, AccessScopes.Restricted],
        ["tomas"] = [AccessScopes.EngAll, AccessScopes.Restricted],
        ["leah"] = [AccessScopes.EngAll, AccessScopes.Restricted],
        ["grace"] = [AccessScopes.EngAll, AccessScopes.Restricted],   // Chapter 21's runner asks Q2, Q4 and Q7 as Grace
    };

    public static ClaimsPrincipal Principal(string user) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, user.ToLowerInvariant()), .. Groups[user].Select(g => new Claim(AccessScope.GroupClaim, g))], Scheme));

    public static AccessScope ScopeOf(string user) => AccessScope.Of([.. Groups[user]]);
}

public sealed class TestUserHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    IHostEnvironment environment) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!environment.IsDevelopment()) return Task.FromResult(AuthenticateResult.NoResult());
        if (!Request.Headers.TryGetValue(TestUsers.Header, out var user) || user.Count != 1)
            return Task.FromResult(AuthenticateResult.NoResult());
        return Task.FromResult(TestUsers.Groups.ContainsKey(user[0]!)
            ? AuthenticateResult.Success(new AuthenticationTicket(TestUsers.Principal(user[0]!), TestUsers.Scheme))
            : AuthenticateResult.Fail($"Unknown test user '{user[0]}'."));
    }
}

using System.Security.Claims;
using Contoso.Atlas.Core.Search;
using Contoso.Atlas.Core.Search.Routing;

namespace Contoso.Atlas.Api;

/// <summary>
/// Chapter 17: POST /api/ask routes the question (rules, then the classifier) and POST /api/ask/{mode} forces one of
/// vector, local, global or drift; any other mode is a 400. Both return the route with the answer as JSON (Chapter 19
/// makes them stream). Until Chapter 19 adds authentication, an unauthenticated caller is treated as an operator in
/// Development only, and as holding no group anywhere else.
/// </summary>
public static class AskEndpoints
{
    public static IEndpointRouteBuilder MapAskEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/ask", async (AskRequest request, ClaimsPrincipal user, IHostEnvironment env, AskService ask, CancellationToken ct) =>
            TypedResults.Ok(await ask.AnswerAsync(request, ScopeOf(user, env), null, ct)));

        app.MapPost("/api/ask/{mode}", async Task<IResult> (string mode, AskRequest request, ClaimsPrincipal user, IHostEnvironment env,
            AskService ask, CancellationToken ct) =>
            AskModes.IsKnown(mode)
                ? TypedResults.Ok(await ask.AnswerAsync(request, ScopeOf(user, env), mode, ct))
                : TypedResults.BadRequest(new { error = $"Unknown mode '{mode}'. Use one of: {string.Join(", ", AskModes.All)}." }));
        return app;
    }

    private static AccessScope ScopeOf(ClaimsPrincipal user, IHostEnvironment env) =>
        user.Identity?.IsAuthenticated == true ? AccessScope.From(user)
        : env.IsDevelopment() ? AccessScope.Operator
        : AccessScope.From(user);
}

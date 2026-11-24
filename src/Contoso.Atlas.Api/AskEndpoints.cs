using System.Security.Claims;
using System.Threading.RateLimiting;
using Contoso.Atlas.Core.Search;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Search.Routing;
using Microsoft.AspNetCore.RateLimiting;

namespace Contoso.Atlas.Api;

/// <summary>
/// Listing 19.3: POST /api/ask (routed) and POST /api/ask/{mode} (vector, local, global or drift; anything else is a 400)
/// stream server-sent events behind the atlas-operator policy and the "ask" admission limiter: four questions in
/// progress, eight waiting, then a fast 429 instead of minutes in Ollama's queue. A CancellationToken parameter binds to
/// HttpContext.RequestAborted, so closing the tab cancels the question.
/// </summary>
public static class AskEndpoints
{
    public const string OperatorPolicy = "atlas-operator";

    /// <summary>Chapter 20: any caller holding eng-all, once derived artifacts respect access scope.</summary>
    public const string ReaderPolicy = "atlas-reader";
    public const string IgnoreCancellationHeader = "X-Atlas-Ignore-Cancellation";

    public static IServiceCollection AddAskAdmission(this IServiceCollection services)
    {
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddConcurrencyLimiter("ask", l =>
            {
                l.PermitLimit = 4;                       // questions in progress at once
                l.QueueLimit = 8;                        // then 429, before Ollama's queue
                l.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
            });
        });
        services.AddAuthentication(TestUsers.Scheme)
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TestUserHandler>(TestUsers.Scheme, null);
        // Only callers who hold both scopes, until Chapter 20 relaxes the rule.
        services.AddAuthorizationBuilder().AddPolicy(OperatorPolicy, p => p.RequireAuthenticatedUser()
            .RequireClaim(AccessScope.GroupClaim, AccessScopes.EngAll)
            .RequireClaim(AccessScope.GroupClaim, AccessScopes.Restricted))
            .AddPolicy(ReaderPolicy, p => p.RequireAuthenticatedUser().RequireClaim(AccessScope.GroupClaim, AccessScopes.EngAll));
        return services;
    }

    public static IEndpointRouteBuilder MapAskEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/ask", (AskRequest request, ClaimsPrincipal user, HttpContext http,
                AskStream stream, CancellationToken ct) =>
            TypedResults.ServerSentEvents(Configure(stream, http).RunAsync(request, AccessScope.From(user), null, ct)))
           .RequireAuthorization(ReaderPolicy)               // Chapter 20 relaxes Chapter 19's atlas-operator rule
           .RequireRateLimiting("ask");

        // POST /api/ask/{mode} maps the same way and passes the whitelisted mode instead of null.
        app.MapPost("/api/ask/{mode}", IResult (string mode, AskRequest request, ClaimsPrincipal user, HttpContext http,
                AskStream stream, CancellationToken ct) =>
            AskModes.IsKnown(mode)
                ? TypedResults.ServerSentEvents(Configure(stream, http).RunAsync(request, AccessScope.From(user), mode, ct))
                : TypedResults.BadRequest(new { error = $"Unknown mode '{mode}'. Use one of: {string.Join(", ", AskModes.All)}." }))
           .RequireAuthorization(ReaderPolicy)               // Chapter 20 relaxes Chapter 19's atlas-operator rule
           .RequireRateLimiting("ask");
        return app;
    }

    // The lab's --ignore-cancellation variant reproduces Figure 19.2's red path; honoured in Development only.
    private static AskStream Configure(AskStream stream, HttpContext http)
    {
        stream.IgnoreMapCancellation = http.RequestServices.GetRequiredService<IHostEnvironment>().IsDevelopment()
                                       && http.Request.Headers.ContainsKey(IgnoreCancellationHeader);
        return stream;
    }
}

using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Tests.Fakes;

namespace Contoso.Atlas.Tests.Search;

/// <summary>
/// A small hand-built index for the search chapters' tests: Q1's dependency chain with owners and leads, a
/// PaymentsGateway hub with heavy unrelated edges, one restricted unit, two communities with reports, and vectors from
/// the fake embedder (word buckets) so similarity follows shared words.
/// </summary>
public static class SearchWorld
{
    public const string Fabrikam = "vendor:fabrikam-payments", Gateway = "service:payments-gateway", Refund = "service:refund-worker",
        Billing = "service:billing-service", Carrier = "service:carrier-portal", Platform = "team:payments-platform",
        Finance = "team:finance-engineering", Cx = "team:customer-experience", Dana = "person:dana-whitfield";

    public static GraphEntity E(string id, string name, string description, int degree = 2) =>
        new(id, name, id[..id.IndexOf(':')].ToUpperInvariant(), description, degree, ["eng-all"], []);

    public static GraphRelationship R(string source, string target, double weight, string unit, string kind = "",
        DateOnly? from = null, DateOnly? to = null, string description = "") =>
        new(source, target, kind, description == "" ? $"{source} depends on {target}." : description, weight, [unit], from, to);

    public static TextUnit U(string id, string document, string text, string acl = "eng-all", params string[] sections) =>
        new(id, document, 0, $"{document}\n\n{text}", "h", 20, 0, sections.Length == 0 ? ["Dependencies"] : sections, null, null, acl, "chunker@v1");

    public static InMemoryGraphStore Store()
    {
        var store = new InMemoryGraphStore();
        store.Entities.AddRange(
        [
            E(Fabrikam, "Fabrikam Payments", "Card and payout processor; Fabrikam outages stop payments.", 3),
            E(Gateway, "PaymentsGateway", "Gateway that sends card payments to Fabrikam Payments.", 18),
            E(Refund, "RefundWorker", "Worker that sends refunds to Fabrikam Payments.", 3),
            E(Billing, "BillingService", "Billing calls PaymentsGateway to charge customers.", 2),
            E(Carrier, "CarrierPortal", "Portal that pays carriers through PaymentsGateway.", 2),
            E(Platform, "Payments Platform", "Team that owns PaymentsGateway.", 1),
            E(Finance, "Finance Engineering", "Team that owns RefundWorker and BillingService.", 2),
            E(Cx, "Customer Experience", "Team that owns CarrierPortal.", 1),
            E(Dana, "Dana Whitfield", "Tech lead of PaymentsGateway.", 1),
        ]);
        for (int i = 1; i <= 12; i++)
        {
            store.Entities.Add(E($"technology:lib-{i:D2}", $"Lib{i:D2}", "A logging library.", 1));
            store.Relationships.Add(R(Gateway, $"technology:lib-{i:D2}", 20, "u-hub", description: "Uses a logging library."));
        }
        store.Relationships.AddRange(
        [
            R(Gateway, Fabrikam, 9, "u-adr23"),
            R(Refund, Fabrikam, 8, "u-rbrw"),
            R(Billing, Gateway, 5, "u-wiki88"),
            R(Carrier, Gateway, 5, "u-rbcp"),
            R(Platform, Gateway, 10, "u-wiki412", "OWNS", new DateOnly(2024, 1, 1), description: "Payments Platform owns PaymentsGateway."),
            R(Finance, Refund, 10, "u-wiki412", "OWNS", new DateOnly(2025, 7, 1), description: "Finance Engineering owns RefundWorker."),
            R(Platform, Refund, 10, "u-wiki412", "OWNS", null, new DateOnly(2025, 7, 1), description: "Payments Platform owned RefundWorker."),
            R(Finance, Billing, 10, "u-wiki412", "OWNS", description: "Finance Engineering owns BillingService."),
            R(Cx, Carrier, 10, "u-wiki412", "OWNS", description: "Customer Experience owns CarrierPortal."),
            R(Dana, Gateway, 10, "u-wiki412", "LEADS", new DateOnly(2025, 7, 1), description: "Dana Whitfield leads PaymentsGateway."),
            R(Fabrikam, Refund, 1, "u-contract", description: "Contract terms for refunds."),
        ]);
        store.Units.AddRange(
        [
            U("u-adr23", "DOC-ADR-0023", "PaymentsGateway calls Fabrikam Payments directly for card authorizations.", sections: "Decision"),
            U("u-rbrw", "DOC-RB-refund-worker", "Service: RefundWorker. Dependency: Fabrikam Payments. Type: direct."),
            U("u-wiki88", "DOC-WIKI-0088", "BillingService charges customers through PaymentsGateway."),
            U("u-rbcp", "DOC-RB-carrier-portal", "Service: CarrierPortal. Dependency: PaymentsGateway. Type: direct."),
            U("u-wiki412", "DOC-WIKI-0412", "Owners: Payments Platform owns PaymentsGateway (tech lead Dana Whitfield)."),
            U("u-hub", "DOC-RB-payments-gateway", "PaymentsGateway logs through twelve libraries."),
            U("u-contract", "DOC-CTR-FABRIKAM-2024", "The restricted contract terms.", "fin-eng-restricted"),
        ]);
        store.Mentions.AddRange([new("u-adr23", Fabrikam), new("u-rbrw", Fabrikam), new("u-contract", Fabrikam), new("u-adr23", Gateway)]);
        store.Communities.AddRange(
        [
            new GraphCommunity("c0", 0, null, [Billing, Carrier, Cx, Dana, Fabrikam, Finance, Gateway, Platform, Refund]),
            new GraphCommunity("c0.0", 1, "c0", [Fabrikam, Gateway, Refund]),
            new GraphCommunity("c0.1", 1, "c0", [Billing, Carrier, Cx, Dana, Finance, Platform]),
            new GraphCommunity("c1", 0, null, ["service:route-optimizer"]),
        ]);
        store.Reports.AddRange(
        [
            Report("c0", 0, "Payments and its owners", "Payments depend on Fabrikam; teams own each service.", "u-wiki412", "u-adr23"),
            Report("c0.0", 1, "Fabrikam dependency", "PaymentsGateway and RefundWorker call Fabrikam directly.", "u-adr23", "u-rbrw"),
            Report("c0.1", 1, "Payment callers and owners", "BillingService and CarrierPortal call PaymentsGateway.", "u-wiki88", "u-rbcp"),
            Report("c1", 0, "Routing", "RouteOptimizer incidents in 2025 came from credentials and drift.", "u-wiki412"),
        ]);
        return store;
    }

    public static CommunityReport Report(string id, int level, string title, string summary, params string[] units) =>
        new(id, level, title, summary, 5, "e",
            [.. units.Select((u, i) => new Finding($"{title} finding {i + 1}.", $"Explanation {i + 1} for {title}.", [], [u]))],
            [], ["eng-all"], [], CitationResolver.MembershipHash([id]), "community-report@v1");

    /// <summary>Entity, unit and report vectors from the fake embedder, as Chapter 10 and 12 would store them.</summary>
    public static InMemoryVectorIndex Vectors(InMemoryGraphStore store, FakeEmbeddingGenerator embedder)
    {
        var index = new InMemoryVectorIndex();
        foreach (var e in store.Entities) index.Vectors[VectorTarget.Entities][e.Id] = embedder.Vector($"{e.Name} {e.Description}");
        foreach (var u in store.Units) index.Vectors[VectorTarget.TextUnits][u.Id] = embedder.Vector(u.Text);
        foreach (var r in store.Reports) index.Vectors[VectorTarget.CommunityReports][r.CommunityId] = embedder.Vector($"{r.Title} {r.Summary}");
        return index;
    }
}

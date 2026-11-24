using Contoso.Atlas.Core.Search.Query;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Contoso.Atlas.Tests.Search;

// Chapter 17, Section 17.4: the generated-query guard (SELECT only, no ';', whitelisted tables), the runner's refusal
// before any connection, the read-only role script, and Neo4j's template registry.
public sealed class QueryGuardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("SELECT count(*) FROM relationships WHERE source_id = @p1 OR target_id = @p1")]
    [InlineData("select e.name, count(r.*) from entities e join relationships r on r.source_id = e.id group by e.name order by 2 desc")]
    [InlineData("SELECT d.id FROM documents d, text_units t WHERE t.document_id = d.id AND d.source_date >= @p1::date")]
    [InlineData("SELECT t.name FROM relationships r JOIN entities t ON t.id = r.source_id AND t.type = 'TEAM' WHERE r.target_id = @p1")]
    [InlineData("SELECT extract(year FROM source_date) AS y, count(*) FROM documents GROUP BY 1")]
    [InlineData("SELECT substring(title FROM 1 FOR 10) FROM documents")]
    [InlineData("SELECT id FROM entities WHERE id IN (SELECT entity_id FROM community_members WHERE community_id = @p1)")]
    [InlineData("SELECT x.n FROM (SELECT count(*) AS n FROM mentions) x")]
    [InlineData("SELECT c.id FROM public.communities c LEFT JOIN community_reports r ON r.community_id = c.id")]
    [InlineData("SELECT \"id\" FROM \"documents\"")]
    [InlineData("  SELECT cast(level AS int) FROM communities WHERE parent_id IS NULL")]
    [InlineData("SELECT a.id FROM entities a JOIN mentions m ON m.entity_id = a.id, documents d WHERE d.id = @p2")]
    [InlineData("SELECT pg_sleep(30)")]   // passes the guard: the timeout layer stops it (Exercise 4)
    public void Guard_AllowsSelectsOverWhitelistedTables(string sql)
    {
        Assert.True(QueryGuard.IsAllowed(sql, out var reason), reason);
    }

    [Theory]
    [InlineData("DELETE FROM relationships", "not a SELECT")]
    [InlineData("UPDATE entities SET name = 'x'", "not a SELECT")]
    [InlineData("WITH x AS (DELETE FROM entities RETURNING *) SELECT * FROM x", "not a SELECT")]
    [InlineData("SET default_transaction_read_only = off", "not a SELECT")]
    [InlineData("SELECT 1; DROP TABLE documents", "';'")]
    [InlineData("SELECT * FROM documents;", "';'")]
    [InlineData("SELECT * FROM pg_shadow", "not whitelisted")]
    [InlineData("SELECT * FROM pg_catalog.pg_authid", "not whitelisted")]
    [InlineData("SELECT * FROM documents d JOIN pg_roles r ON true", "not whitelisted")]
    [InlineData("SELECT * FROM documents, information_schema.tables", "not whitelisted")]
    [InlineData("SELECT id FROM entities WHERE id IN (SELECT usename FROM pg_user)", "not whitelisted")]
    [InlineData("SELECT * FROM generate_series(1, 10)", "function")]
    [InlineData("SELECT * FROM documents, LATERAL pg_ls_dir('.') f", "function")]
    [InlineData("SELECT * FROM dblink('host=x', 'select 1') AS t(a int)", "function")]
    [InlineData("SELECT * INTO stolen FROM documents", "INTO")]
    [InlineData("SELECT * FROM documents -- harmless", "comment")]
    [InlineData("SELECT * FROM /* hidden */ documents", "comment")]
    [InlineData("SELECT * FROM", "without a table")]
    [InlineData("", "empty")]
    [InlineData("   ", "empty")]
    [InlineData("EXPLAIN ANALYZE SELECT * FROM documents", "not a SELECT")]
    [InlineData("SELECTX * FROM documents", "not a SELECT")]
    public void Guard_RejectsWithAReason(string sql, string reasonPart)
    {
        Assert.False(QueryGuard.IsAllowed(sql, out var reason));
        Assert.Contains(reasonPart, reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Guard_StringLiteralsCantHideOrFakeTableNames()
    {
        Assert.True(QueryGuard.IsAllowed("SELECT id FROM documents WHERE title = 'FROM pg_shadow'", out _));
        Assert.False(QueryGuard.IsAllowed("SELECT 'documents' FROM pg_shadow", out _));
    }

    [Fact]
    public void Guard_WhitelistIsListing17_7sGrant()
    {
        var role = Core.Storage.SqlResource.Read("Storage/PostgreSql/query-role.sql");
        Assert.Contains("CREATE ROLE atlas_query LOGIN;", role);
        Assert.Contains("ALTER ROLE atlas_query SET default_transaction_read_only = on;", role);
        Assert.Contains("ALTER ROLE atlas_query SET statement_timeout = '5s';", role);
        Assert.DoesNotContain("PASSWORD", role.Replace("ALTER ROLE atlas_query PASSWORD", ""));
        foreach (var table in QueryGuard.Tables) Assert.Contains(table, role);
    }

    [Fact]
    public async Task Runner_RejectsBeforeOpeningAConnection()
    {
        await using var nowhere = NpgsqlDataSource.Create("Host=atlas-query.invalid;Username=atlas_query;Timeout=1");
        var runner = new GeneratedQueryRunner(nowhere, Options.Create(new QueryOptions()));
        var result = await runner.RunAsync(new GeneratedQuery("DELETE FROM relationships", []), Ct);
        Assert.False(result.Ok);
        Assert.Equal("not a SELECT statement", result.Rejected);
        Assert.Empty(result.Rows);
    }

    [Fact]
    public void Options_DefaultToTheRolesTimeout_AndTheQueryConnectionStringIsASecret()
    {
        Assert.Equal(5, new QueryOptions().TimeoutSeconds);
        Assert.Equal("", new PostgreSqlOptions().QueryConnectionString);
    }

    [Fact]
    public void Templates_BindKnownIdsAndParameters_AppendTheLimitInCode_AndRejectEverythingElse()
    {
        var selection = new TemplateSelection("dependents-within-two-hops", new() { ["entityId"] = "vendor:fabrikam-payments" });
        Assert.True(QueryTemplates.TryBind(selection, 50, out var cypher, out var parameters, out _));
        Assert.EndsWith("\nLIMIT $limit", cypher);
        Assert.Equal(50, parameters["limit"]);
        Assert.Equal("vendor:fabrikam-payments", parameters["entityId"]);
        Assert.Contains("MATCH (v:Entity {id: $entityId})", cypher);

        Assert.False(QueryTemplates.TryBind(selection with { Template = "drop-everything" }, 50, out _, out _, out var r1));
        Assert.Contains("unknown template", r1);
        Assert.False(QueryTemplates.TryBind(new TemplateSelection("dependents-within-two-hops", new() { ["entityId"] = "vendor:x", ["limit"] = "9999" }), 50, out _, out _, out var r2));
        Assert.Contains("no parameter 'limit'", r2);
        Assert.False(QueryTemplates.TryBind(new TemplateSelection("dependents-within-two-hops", new()), 50, out _, out _, out var r3));
        Assert.Contains("needs 'entityId'", r3);
        Assert.False(QueryTemplates.TryBind(new TemplateSelection("dependents-within-two-hops", new() { ["entityId"] = "x}) DETACH DELETE (n" }), 50, out _, out _, out var r4));
        Assert.Contains("not an entity id", r4);
        Assert.Contains("dependents-within-two-hops(entityId)", QueryTemplates.Catalog);
    }

    [Fact]
    public void Prompts_AreListing17_8AndTheTemplateSelector()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "prompts");
        var sql = QueryPrompt.Load(dir, TextToSql.FileName);
        Assert.Equal("text-to-sql@v1", sql.Version);
        Assert.Contains("- Cast each parameter to its column's type, for example @p1::int or @p2::date.", sql.Template);
        Assert.Contains("Tables you may read: documents(", sql.Render("q", "schema", QuerySchema.Description));
        Assert.Equal("template-select@v1", QueryPrompt.Load(dir, TemplateSelector.FileName).Version);
    }
}

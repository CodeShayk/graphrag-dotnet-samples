using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Contoso.Atlas.Labs.Chapter01;

namespace Contoso.Atlas.Tests.Corpus;

// Chapter 1: the sample corpus carries the facts and quirks the signature questions depend on,
// and the inventory command counts it by type, format and ACL group.
public sealed class CorpusSampleTests
{
    private static readonly string[] Restricted =
        ["CTR-FABRIKAM-2024", "CTR-NORTHWIND-2025", "PM-2025-009", "PM-2025-013", "PM-2025-017"];

    [Fact]
    public void AclManifest_CoversEveryDocument_AndRestrictsExactlyTheFiveDocuments()
    {
        var acl = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(TestCorpus.AclManifestPath))!;
        var ids = TestCorpus.Files.Select(Path.GetFileNameWithoutExtension).ToHashSet();

        Assert.Equal(ids.Order(), acl.Keys.Order());
        Assert.All(acl.Values, group => Assert.Contains(group, new[] { "eng-all", "fin-eng-restricted" }));
        Assert.Equal(Restricted.Order(), acl.Where(kv => kv.Value == "fin-eng-restricted").Select(kv => kv.Key).Order());
    }

    [Fact]
    public void FileNames_FollowTheCorpusIdentifierForms()
    {
        var pattern = new Regex(@"^(PM-\d{4}-\d{3}|ADR-\d{4}|RB-[a-z-]+|WIKI-\d{4}|HO-\d{4}-W\d{2}|CTR-[A-Z]+-\d{4})$");
        Assert.All(TestCorpus.Files, f => Assert.Matches(pattern, Path.GetFileNameWithoutExtension(f)));
    }

    [Fact]
    public void Inventory_CountsTypesFormatsAndGroups()
    {
        var report = CorpusInventory.Take(TestCorpus.Root);

        Assert.Equal(TestCorpus.Files.Count, report.Total);
        Assert.Empty(report.MissingFromAcl);
        Assert.Empty(report.UnknownFiles);
        Assert.Equal(["ADR", "Contract", "Handoff note", "Postmortem", "Runbook", "Wiki page"], report.ByType.Keys.Order());
        Assert.Equal(["HTML", "Markdown", "PDF", "Plain text", "Word"], report.ByFormat.Keys.Order());
        Assert.Equal(5, report.ByAclGroup["fin-eng-restricted"]);
        Assert.Equal(22, report.Postmortems2025);
        Assert.True(report.PostmortemsByFormat["PDF"] > 0);
        Assert.True(report.HandoffNotesByFormat["Markdown"] > 0 && report.HandoffNotesByFormat["Plain text"] > 0);
        Assert.Equal(2, report.ByType["Contract"]);
    }

    [Fact]
    public void Inventory_ReportsDocumentsMissingFromTheManifest()
    {
        var copy = Directory.CreateTempSubdirectory("atlas-inventory-");
        try
        {
            File.WriteAllText(Path.Combine(copy.FullName, "ADR-0001.md"), "# ADR-0001");
            File.WriteAllText(Path.Combine(copy.FullName, "notes.bin"), "?");
            File.WriteAllText(Path.Combine(copy.FullName, "acl.json"), "{}");

            var report = CorpusInventory.Take(copy.FullName);

            Assert.Equal(["ADR-0001"], report.MissingFromAcl);
            Assert.Equal(["notes.bin"], report.UnknownFiles);
            Assert.Equal(CorpusInventory.MissingAcl, Assert.Single(report.Items).AclGroup);
        }
        finally
        {
            copy.Delete(recursive: true);
        }
    }

    [Fact]
    public void Q1SecondHopEvidence_NeverMentionsFabrikam()
    {
        // Section 1.3: WIKI-0088 and the CarrierPortal runbook hold the second hop, and neither mentions Fabrikam.
        var wiki = File.ReadAllText(TestCorpus.PathOf("WIKI-0088"));
        var runbook = DocxXml("RB-carrier-portal");

        Assert.Contains("BillingService depends on PaymentsGateway", wiki);
        Assert.Contains("PaymentsGateway", runbook);
        Assert.DoesNotContain("Fabrikam", wiki, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Fabrikam", runbook, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Q1FirstHopEvidence_NamesFabrikamDirectly()
    {
        Assert.Contains("PaymentsGateway (pay-gw), owned by Payments Platform, calls Fabrikam Payments directly",
            File.ReadAllText(TestCorpus.PathOf("ADR-0023")));
        Assert.Contains("Fabrikam Payments", DocxXml("RB-refund-worker"));
    }

    [Fact]
    public void RouteOptimizerIncidents_AreTheThreeIn2025()
    {
        var routeOptimizer = TestCorpus.Files
            .Where(f => Path.GetFileName(f).StartsWith("PM-2025-", StringComparison.Ordinal) && f.EndsWith(".md", StringComparison.Ordinal))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"^Incident date: [^\n]*Services affected: [^\n]*RouteOptimizer", RegexOptions.Multiline))
            .Select(Path.GetFileNameWithoutExtension);

        Assert.Equal(["PM-2025-004", "PM-2025-011", "PM-2025-019"], routeOptimizer.Order());
    }

    [Fact]
    public void SomeHandoffNotes_AreWindows1252_AndNotValidUtf8()
    {
        var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var invalid = TestCorpus.Files
            .Where(f => Path.GetFileName(f).StartsWith("HO-", StringComparison.Ordinal))
            .Where(f =>
            {
                try { strict.GetString(File.ReadAllBytes(f)); return false; }
                catch (DecoderFallbackException) { return true; }
            })
            .ToList();

        Assert.NotEmpty(invalid);
        Assert.Contains(File.ReadAllBytes(invalid[0]), b => b == 0xE1);     // the a-acute in Tomás, as one Windows-1252 byte
    }

    [Fact]
    public void Wiki0457_CarriesHiddenText_AndTheRosHomonymPageIsFrom2023()
    {
        Assert.Contains("style=\"display:none\"", File.ReadAllText(TestCorpus.PathOf("WIKI-0457")));
        var homonym = File.ReadAllText(TestCorpus.PathOf("WIKI-0142"));
        Assert.Contains("Return Order Service (ROS)", homonym);
        Assert.Contains("content=\"2023-", homonym);
    }

    [Fact]
    public void PdfDocuments_HaveAtLeastThreePages()
    {
        foreach (var pdf in TestCorpus.Files.Where(f => f.EndsWith(".pdf", StringComparison.Ordinal)))
        {
            var text = Encoding.Latin1.GetString(File.ReadAllBytes(pdf));
            Assert.True(Regex.Count(text, @"/Type\s*/Page\b") >= 3, $"{Path.GetFileName(pdf)} has fewer than three pages");
        }
    }

    private static string DocxXml(string corpusId)
    {
        using var zip = ZipFile.OpenRead(TestCorpus.PathOf(corpusId));
        using var reader = new StreamReader(zip.GetEntry("word/document.xml")!.Open());
        return reader.ReadToEnd();
    }
}

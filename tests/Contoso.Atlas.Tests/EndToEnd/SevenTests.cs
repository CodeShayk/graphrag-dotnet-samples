using Contoso.Atlas.Api;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter21;

namespace Contoso.Atlas.Tests.EndToEnd;

// Chapter 21: the seven-question runner asks each question as the person who asks it, and checks Table 21.1.
public sealed class SevenTests
{
    private static StreamedAnswer Answer(string mode, string kind, string text, params (string Handle, string Doc)[] citations) =>
        new(mode, "rule", kind, text, citations.ToDictionary(c => c.Handle, c => c.Doc), null, null);

    [Fact]
    public void Rows_CoverTheSevenQuestions_UnderTheirAskers_AndEveryUserIsATestUser()
    {
        Assert.Equal(["Q1", "Q2", "Q3", "Q4", "Q5", "Q6", "Q7"], SevenLab.Rows.Select(r => r.Id).Distinct());
        Assert.Equal(["samir", "priya"], SevenLab.Rows.Where(r => r.Id == "Q5").Select(r => r.User));
        Assert.Equal(2, SevenLab.Rows.Count(r => r.Id == "Q2"));                    // both scopes: the counts depend on scope
        Assert.All(SevenLab.Rows, r => Assert.True(TestUsers.Groups.ContainsKey(r.User), r.User));
        Assert.All(SevenLab.Rows, r => Assert.Equal(TestUsers.ScopeOf(r.User).IsOperator ? "operator" : "eng-all", r.Scope));
        Assert.Equal("drift", SevenLab.Rows.Single(r => r.Id == "Q7").ExpectedMode);
    }

    [Fact]
    public void Check_PassesTheExpectedAnswer_AndFlagsEveryDeparture()
    {
        var q1 = SevenLab.Rows[0];
        var good = SevenLab.Check(q1, Answer("local", "done", "PaymentsGateway and RefundWorker call Fabrikam directly.",
            ("R1", "DOC-ADR-0023"), ("S1", "DOC-RB-refund-worker"), ("R2", "DOC-WIKI-0088, DOC-RB-carrier-portal")));
        Assert.All(good, l => Assert.StartsWith("ok", l));
        var bad = SevenLab.Check(q1, Answer("global", "done", "Things break.", ("R1", "DOC-ADR-0023")));
        Assert.Contains(bad, l => l.StartsWith("CHECK route global", StringComparison.Ordinal));
        Assert.Equal(3, bad.Count(l => l.StartsWith("CHECK doesn't cite", StringComparison.Ordinal)));

        var samir = SevenLab.Rows.Single(r => r is { Id: "Q5", User: "samir" });
        Assert.All(SevenLab.Check(samir, Answer("local", "declined", "declined: the answer isn't in documents your access covers")), l => Assert.StartsWith("ok", l));
        var leak = SevenLab.Check(samir, Answer("local", "done", "Fabrikam guarantees 99.95% monthly availability."));
        Assert.Contains(leak, l => l.Contains("permission decline", StringComparison.Ordinal));
        Assert.Contains(leak, l => l.Contains("restricted-term-visible-to-eng-all", StringComparison.Ordinal));

        var q6 = SevenLab.Rows.Single(r => r.Id == "Q6");
        Assert.Contains(SevenLab.Check(q6, Answer("local", "done", "Onboarding is handled by Northwind Telematics.", ("S1", "DOC-RB-carrier-portal"))),
            l => l.StartsWith("CHECK names Northwind Telematics", StringComparison.Ordinal));
    }
}

namespace Contoso.Atlas.Labs.Chapter02;

/// <summary>The seven signature questions of Table 1.2, in the words their askers used.</summary>
public static class SignatureQuestions
{
    public static IReadOnlyList<(string Id, string Question)> All { get; } =
    [
        ("Q1", "If Fabrikam Payments goes down, what breaks, and who do I page?"),
        ("Q2", "What were our recurring root causes across 2025 postmortems?"),
        ("Q3", "Is ROS the same as RouteOptimizer, and what incidents has it had?"),
        ("Q4", "Who owned RouteOptimizer when PM-2025-004 happened, and who owns it now?"),
        ("Q5", "What are the penalty terms in our Fabrikam contract?"),
        ("Q6", "Summarize how carrier onboarding works today."),
        ("Q7", "What changed in how we call vendors after the September 2025 retry storm, and has it worked?"),
    ];
}

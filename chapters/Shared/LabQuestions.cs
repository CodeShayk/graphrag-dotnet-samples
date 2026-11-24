namespace Contoso.Atlas.Labs;

/// <summary>The seven signature questions (Table 1.2) for the search labs, addressed as q1 to q7 on the command line.</summary>
public static class LabQuestions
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

    /// <summary>"q1" (any case) to its id and text; anything else is a free-text question with the id "free".</summary>
    public static (string Id, string Question) Resolve(string value) =>
        All.FirstOrDefault(q => string.Equals(q.Id, value, StringComparison.OrdinalIgnoreCase)) is { Id: not null } known
            ? known
            : ("free", value);
}

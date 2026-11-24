using System.ComponentModel;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Contoso.Atlas.Core.Resolution;

[JsonConverter(typeof(JsonStringEnumConverter<Verdict>))]
public enum Verdict
{
    [JsonStringEnumMemberName("unsure")] Unsure,
    [JsonStringEnumMemberName("same")] Same,
    [JsonStringEnumMemberName("different")] Different
}

public sealed record AdjudicationVerdict(
    [property: JsonRequired, Description("same, different or unsure")] Verdict Verdict,
    [property: Description("One sentence naming the deciding detail")] string Reason);

public sealed class Adjudicator(
    [FromKeyedServices("extraction")] IChatClient chat, AdjudicationPrompt prompt)
{
    public async Task<AdjudicationVerdict> AdjudicateAsync(
        EntityRecord a, EntityRecord b, CancellationToken ct)
    {
        List<ChatMessage> messages = prompt.Render(a, b);   // neutralizes <record> tags in field text
        var response = await chat.GetResponseAsync<AdjudicationVerdict>(messages, cancellationToken: ct);

        if (!response.TryGetResult(out var verdict) || !Enum.IsDefined(verdict.Verdict))
            return new AdjudicationVerdict(Verdict.Unsure, "Unparseable or out-of-vocabulary verdict.");

        return verdict;
    }
}

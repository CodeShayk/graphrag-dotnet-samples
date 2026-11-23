using Contoso.Atlas.Core.Extraction;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Contoso.Atlas.Tests.Llm;

// Chapter 4: draft extraction records, validate-and-retry-once, and per-client timeouts.
public sealed class StructuredOutputTests
{
    private const string Valid =
        """{"Entities":[{"Name":"RefundWorker","Type":"SERVICE","Description":"settles refunds"},{"Name":"Fabrikam Payments","Type":"VENDOR","Description":"payment processor"}],"Relationships":[{"Source":"RefundWorker","Target":"Fabrikam Payments","Description":"calls for payouts","Strength":9}]}""";

    private const string WrongType =
        """{"Entities":[{"Name":"RefundWorker","Type":"WORKER","Description":"settles refunds"}],"Relationships":[{"Source":"RefundWorker","Target":"RouteManager","Description":"calls","Strength":3}]}""";

    private static readonly StructuredCaller Caller = new(NullLogger<StructuredCaller>.Instance);

    private static List<ChatMessage> Messages() =>
        [new(ChatRole.System, "prompt: lab@v1\nExtract."), new(ChatRole.User, "RefundWorker calls Fabrikam Payments.")];

    [Fact]
    public void Validate_RejectsUnknownTypesAndUndeclaredEndpoints()
    {
        var result = System.Text.Json.JsonSerializer.Deserialize<ExtractionResult>(WrongType)!;
        Assert.Equal(
        [
            "Entity 'RefundWorker' has type 'WORKER', which is not in the list.",
            "Relationship 'RefundWorker' -> 'RouteManager' names an entity you did not list.",
        ], result.Validate());
        Assert.Empty(System.Text.Json.JsonSerializer.Deserialize<ExtractionResult>(Valid)!.Validate());
    }

    [Fact]
    public async Task ValidReply_ReturnsOnTheFirstCall()
    {
        var chat = new FakeChatClient((_, _) => FakeChatClient.Text(Valid));
        var result = await Caller.GetValidatedAsync<ExtractionResult>(chat, Messages(), r => r.Validate(), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(2, result.Entities.Count);
        Assert.Equal(1, chat.CallCount);
        Assert.NotNull(chat.Calls[0].Options?.ResponseFormat);      // GetResponseAsync<T> asks for a JSON schema
    }

    [Fact]
    public async Task InvalidReply_IsRetriedOnceWithTheErrorsAppended()
    {
        var chat = new FakeChatClient((messages, _) => FakeChatClient.Text(messages.Count == 2 ? WrongType : Valid));
        var result = await Caller.GetValidatedAsync<ExtractionResult>(chat, Messages(), r => r.Validate(), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(2, chat.CallCount);
        var retry = chat.Calls[1].Messages;
        Assert.Equal(4, retry.Count);
        Assert.Equal(ChatRole.Assistant, retry[2].Role);
        Assert.Equal(WrongType, retry[2].Text);
        Assert.StartsWith("Your reply broke these rules:\n- Entity 'RefundWorker' has type 'WORKER'", retry[3].Text, StringComparison.Ordinal);
        Assert.EndsWith("Return the corrected JSON only.", retry[3].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoFailures_ReturnDefault_SoTheCallerCanQuarantine()
    {
        var chat = new FakeChatClient((_, _) => FakeChatClient.Text("not json at all"));
        var result = await Caller.GetValidatedAsync<ExtractionResult>(chat, Messages(), r => r.Validate(), TestContext.Current.CancellationToken);

        Assert.Null(result);
        Assert.Equal(2, chat.CallCount);
        Assert.Contains("The reply did not match the requested JSON schema.", chat.Calls[1].Messages[^1].Text);
    }

    [Fact]
    public async Task LengthLimitedReply_IsNeverRepaired()
    {
        var chat = new FakeChatClient((_, _) => FakeChatClient.Text("""{"Entities":[{"Name":"Refu""", finish: ChatFinishReason.Length));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Caller.GetValidatedAsync<ExtractionResult>(chat, Messages(), r => r.Validate(), TestContext.Current.CancellationToken));
        Assert.Equal("Output hit the length limit; retry with a smaller unit.", ex.Message);
        Assert.Equal(1, chat.CallCount);
    }

    [Fact]
    public async Task Timeout_SurfacesAsTimeoutException_AndCallerCancellationStaysACancellation()
    {
        using var slow = new TimeoutChatClient(new SlowChatClient(), TimeSpan.FromMilliseconds(50));

        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => slow.GetResponseAsync("long report", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("not retried", timeout.Message);

        using var generous = new TimeoutChatClient(new SlowChatClient(), TimeSpan.FromMinutes(5));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        caller.CancelAfter(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => generous.GetResponseAsync("long report", cancellationToken: caller.Token));
    }

    private sealed class SlowChatClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return FakeChatClient.Text("late");
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

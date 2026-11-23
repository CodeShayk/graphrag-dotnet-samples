namespace Contoso.Atlas.Labs.Chapter04;

/// <summary>Counts chat requests that reach the model.</summary>
public sealed class ModelCallCounter
{
    private int _chatCalls;

    public int ChatCalls => Volatile.Read(ref _chatCalls);

    public void Increment() => Interlocked.Increment(ref _chatCalls);
}

/// <summary>An HTTP handler under the "ollama" client that counts /api/chat requests (the innermost layer).</summary>
public sealed class CountingHandler(ModelCallCounter counter) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri?.AbsolutePath.EndsWith("/api/chat", StringComparison.Ordinal) == true)
            counter.Increment();
        return base.SendAsync(request, cancellationToken);
    }
}

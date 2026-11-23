using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace Contoso.Atlas.Core.Llm;

public static partial class LlmServiceCollectionExtensions
{
    public static IServiceCollection AddOllamaHttpClient(this IServiceCollection services, IConfiguration config)
    {
        IHttpClientBuilder ollama = services.AddHttpClient("ollama", c =>
            {
                c.BaseAddress = new Uri(config["Atlas:Ollama:Endpoint"] ?? "http://localhost:11434");
                c.Timeout = TimeSpan.FromMinutes(15);   // backstop above every per-client budget
            });

        // The compiler reports EXTEXP0001 at the start of the statement that calls the experimental API, so the
        // call gets a statement of its own and the suppression still covers that one line only.
#pragma warning disable EXTEXP0001 // experimental
        ollama.RemoveAllResilienceHandlers();           // drop handlers inherited from service defaults
#pragma warning restore EXTEXP0001

        ollama.AddResilienceHandler("ollama-breaker", pipeline =>
                pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
                {
                    FailureRatio = 0.5,
                    MinimumThroughput = 4,
                    SamplingDuration = TimeSpan.FromMinutes(5),
                    BreakDuration = TimeSpan.FromMinutes(1),
                }));
        return services;
    }
}

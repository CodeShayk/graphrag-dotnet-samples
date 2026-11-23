using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Core.Llm;

internal static class OllamaChatDefaults
{
    public static void Apply(ChatOptions options, LlmClientSettings s)
    {
        options.ModelId ??= s.Model;            // part of the cache key
        options.Temperature ??= s.Temperature;
        options.Seed ??= s.Seed;

        if (s.Provider != "Ollama") return;     // Ollama-only keys stop here

        options.AdditionalProperties ??= [];
        options.AdditionalProperties["num_ctx"] = s.NumCtx;   // same value as the Modelfile
        options.AdditionalProperties["think"] = false;
        options.AdditionalProperties["keep_alive"] = "10m";
    }
}

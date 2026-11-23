using Microsoft.ML.Tokenizers;

namespace Contoso.Atlas.Core.Chunking;

public sealed class TokenCounter(Tokenizer tokenizer)
{
    public int Count(string text) => tokenizer.CountTokens(text);
}

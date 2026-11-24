# Modelfiles

Atlas bakes each stage's context length into a derived Ollama model (Chapter 3), so every path into Ollama,
including `/v1`, a CLI test or someone else's script, loads the right context.

| Model | File | `num_ctx` | Used for |
|---|---|---:|---|
| `atlas-qwen3-8k` | `atlas-qwen3-8k.Modelfile` | 8192 | extraction, gleaning, adjudication, summarization, community reports |
| `atlas-qwen3-16k` | `atlas-qwen3-16k.Modelfile` | 16384 | answering (and the judge until Chapter 18) |
| `atlas-judge-16k` | `atlas-judge-16k.Modelfile` | 16384 | the judge from Chapter 18 (`FROM gemma3:12b`; `ollama pull gemma3:12b` first) |

Create and check them from the repository root:

```bash
ollama create atlas-qwen3-8k -f modelfiles/atlas-qwen3-8k.Modelfile
ollama create atlas-qwen3-16k -f modelfiles/atlas-qwen3-16k.Modelfile
ollama create atlas-judge-16k -f modelfiles/atlas-judge-16k.Modelfile   # Chapter 18
ollama show atlas-qwen3-8k
ollama ps
```

Atlas also sends the same `num_ctx` on every request (`Atlas:Llm:<key>:NumCtx` from Chapter 4). Keep the two
values equal: a different request value makes Ollama reload the model.

Record the weight blob digest each derived model points at (`ollama show --modelfile atlas-qwen3-8k`, first 12 hex
characters of the FROM blob) in `Atlas:Llm:<key>:Digest`, and recreate the models whenever `qwen3:8b` is re-pulled.

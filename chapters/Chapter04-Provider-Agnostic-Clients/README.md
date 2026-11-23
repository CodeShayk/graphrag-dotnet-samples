# Chapter 4 — Provider-Agnostic AI Clients with Microsoft.Extensions.AI

The lab registers Atlas's three keyed chat clients (`extraction`, `answering`, `judge`) with
`AddAtlasLlm` (`src/Contoso.Atlas.Core/Llm`), in the middleware order of Figure 4.1: options defaults, logging,
distributed cache (keyed with the model digest and `atlas-cache@v1`), OpenTelemetry (`Atlas.Llm`), per-client
timeout, `OllamaApiClient`. It shows a cache hit, a miss after a prompt-version bump, and a provider/model swap
done by configuration alone. The structured-output harness is `StructuredCaller` (validate, retry once).

## Prerequisites

- .NET 10 SDK.
- **Ollama** with the derived models from Chapter 3 (`atlas-qwen3-8k`, `atlas-qwen3-16k`). No Neo4j or PostgreSQL.
- **Digests.** `appsettings.json` leaves every `Atlas:Llm:<key>:Digest` empty on purpose, and the lab refuses to
  start until you set them, because a wrong digest would be stamped into every cache key. Use the first 12 hex
  characters of the FROM blob that `ollama show --modelfile <model>` prints (Chapter 3):

  ```bash
  export Atlas__Llm__extraction__Digest="<atlas-qwen3-8k digest>"
  export Atlas__Llm__answering__Digest="<atlas-qwen3-16k digest>"
  export Atlas__Llm__judge__Digest="<atlas-qwen3-16k digest>"
  ```

  ```powershell
  $env:Atlas__Llm__extraction__Digest = "<atlas-qwen3-8k digest>"
  $env:Atlas__Llm__answering__Digest = "<atlas-qwen3-16k digest>"
  $env:Atlas__Llm__judge__Digest = "<atlas-qwen3-16k digest>"
  ```

## Run it

From the repository root:

```bash
dotnet run --project chapters/Chapter04-Provider-Agnostic-Clients -- cache
dotnet run --project chapters/Chapter04-Provider-Agnostic-Clients -- swap
```

- `cache` sends the same structured extraction request (`GetResponseAsync<ExtractionResult>`) through the
  `extraction` client twice, then again with the system message's first line changed from `prompt: lab@v1` to
  `prompt: lab@v2`. A counting handler under the `"ollama"` HTTP client, the innermost layer, counts the
  requests that reach Ollama: expect 1, 1, 2. `ollama ps` should show `atlas-qwen3-8k` with CONTEXT 8192.
- `swap` asks the `answering` client one question and prints the configured model, the model that answered and
  the loaded context Ollama reports. Point it at another model by configuration alone:

  ```bash
  export Atlas__Models__AnsweringModel="<second-model-tag>"
  export Atlas__Llm__answering__Digest="<second-model-digest>"
  dotnet run --project chapters/Chapter04-Provider-Agnostic-Clients -- swap
  ```

  On a bare tag (no Modelfile `num_ctx`) and with no `OLLAMA_CONTEXT_LENGTH` on the server, a loaded context of
  16384 proves `num_ctx` travelled through `ChatOptions`. Unset both variables afterwards.

## Settings

`appsettings.json` follows Example 4.1: `Atlas:Models:ExtractionModel`/`AnsweringModel`/`JudgeModel` and
`Atlas:Llm:<key>:Provider`/`NumCtx`/`Timeout`/`Temperature`/`Seed`/`Digest`. A hosted provider is an explicit
opt-in (`Atlas:Llm:<key>:Provider` = `OpenAI`); its key, `Atlas:Llm:OpenAI:ApiKey`, comes only from user-secrets
(`dotnet user-secrets set Atlas:Llm:OpenAI:ApiKey <key> --project chapters/Chapter04-Provider-Agnostic-Clients`)
or the environment, and every prompt then leaves the machine.

# Inspect and run a local GGUF model

Use the [Hermes terminal client](CLI.md) with a GGUF model you already have. For chat, also select a trusted native `llama-server` executable from llama.cpp. If you need model files, [browse public GGUF builds](TerminalModelHub.md) in a separate step. Hermes leaves engine installation to you.

Use [`local catalog`](ModelCatalog.md) to compare seven builds offline. Use `local stage FILE.gguf` for a reviewed copy into this profile or `local list` to find existing copies. Staging a standalone model is optional. [Assemble a complete set](TerminalModelAssembly.md) with `local merge FIRST_PART` before launch. The output is a single GGUF. Use `local verify FILE` for a separate [integrity check](ModelIntegrity.md) of any managed copy.

## Inspect without launching

```sh
hermes-dotnet local inspect "./models/example.gguf"
hermes-dotnet local inspect "./models/example.gguf" --context-window 4096 --json
```

Inspection reads the selected file’s GGUF header and tensor table and checks the machine’s CPU and memory. It runs without opening a profile, launching a server or making a model request. The report shows the model’s declared context, the selected token limits and an estimate for one CPU sequence. The JSON report includes `header`, `hardware` and `fit`. It omits the absolute path and tokenizer strings. Model metadata can still contain private names.

Use a direct absolute model path or a path relative to the current directory. Avoid parent segments, links and network prefixes. The reader accepts a single little-endian GGUF v2 or v3 file. Choose standalone text weights for chat. A projector, adapter, draft head or one shard of a split model cannot serve as the chat model.

| CPU estimate | How to use it |
| --- | --- |
| `LikelyFits` | The estimate fits within 80% of currently available RAM. Other processes and runtime buffers can change the result. |
| `TooLarge` | Free memory, lower the context or choose a smaller model before launching. |
| `UnsupportedContext` | Select a context within the model’s declared limit. An explicit request stays visible in the report. |
| `Unknown` | The reader lacks enough information for a confident estimate. Review available RAM yourself. Launch is limited to 8,192 context tokens in this case. |

The default context is 8,192 tokens. Hermes can select 4,096 when the model limit or memory estimate calls for it. To request a specific context, use `--context-window N` between 4,096 and 131,072. The output limit defaults to 1,024 tokens. For chat, `--output-tokens N` must leave at least 1,024 context tokens for input.

## Start a private chat

Managed launch currently requires Linux with readable process and TCP socket information in `/proc`. Use an interactive terminal with standard input, output and diagnostics attached.

```sh
hermes-dotnet --profile default local chat "./models/example.gguf" \
  --executable "/opt/llama.cpp/llama-server" \
  --context-window 4096 --output-tokens 512
```

Supply an absolute path to the executable. Hermes does not search `PATH` or accept extra server flags. Use an engine build that supports the private API key file, CPU execution and OpenAI-compatible chat endpoints. The executable runs with your account’s permissions. Only approve a binary and weights you trust.

1. Check the profile, executable path, SHA-256 digest, model path, RAM estimate and token limits. The digest identifies the selected executable. It does not establish who published it.
2. Wait for `Allow once?` and enter `y` or `yes`. Press Enter to decline. Piped input, a command-line question and `--yes` cannot approve a launch.
3. Hermes starts one local server on IPv4 loopback, checks that the process owns its socket and verifies authentication, the model ID and a short test reply before opening a chat.
4. Type a message at `you ›`. Use `/status` to see the model and limits, `/help` for commands and `/quit` to stop the server. Ctrl+C interrupts startup or a turn. Server failure ends the session without restarting or contacting another provider.

This chat accepts text only. It has no tools, workspace attachments, skill loading or provider switching. Text such as `@file:notes.md` stays literal. The launcher uses a temporary private credential and removes the key file after startup checks. Your default provider and credentials remain unchanged.

The selected profile keeps the conversation and local model ID after the process stops. A new `local chat` command launches a fresh, separately reviewed session. Sending the earlier transcript through the profile’s usual provider requires a separate destination review.

## Offline verification

Run `dotnet test tests/Hermes.Cli.Tests -c Release --filter FullyQualifiedName~LocalModel`. The tests use synthetic GGUF data and a local .NET process fixture. They check command validation, launch approval, chat isolation, startup cancellation and cleanup. The process tests require Linux, readable socket information and enough available memory for the launch check. They do not measure model quality or throughput.

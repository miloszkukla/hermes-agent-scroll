# Research trajectories

A trajectory is one conversation in a JSON Lines dataset. The native CLI can export a saved session, generate independent samples from a prompt file, or condense long samples. These workflows are explicit. Ordinary chat, the desktop client and `batch` do not create research datasets.

**Treat every dataset as private.** It may contain user prompts, source text, model output and tool arguments or results. The converter masks common credential formats, known profile keys and sensitive JSON fields. Review the files before sharing. A redactor cannot identify every secret or confidential fact.

## Export a saved session

```sh
hermes-dotnet sessions list
hermes-dotnet trajectory export SESSION_ID --output ./sample.jsonl
hermes-dotnet sessions export SESSION_ID --format trajectory --output ./another.jsonl
```

Use `latest` or a unique ID prefix in place of `SESSION_ID`. Omit `--output` or use `--output -` to emit the single JSON line on stdout. A named destination must be new. No model request is needed.

The export uses the full visible transcript, including earlier turns that live context compaction has removed from the next model request. It omits hidden system and developer instructions, session titles, attachment bytes and provider reasoning. Text that already appears in a message, including quoted workspace content, remains in that message. Use `--include-reasoning` only if you intend to export stored provider reasoning. It can contain private information.

Each record has `timestamp`, `model`, `completed` and a ShareGPT `conversations` array. Every turn has `from` and `value` fields.

| Role | Contents |
| --- | --- |
| `system` | A new function protocol with a `<tools>` block. The session database retains observed tool names, so historical exports use generic object schemas. Generated samples use the specific schemas offered to the model. |
| `human` | User text. |
| `gpt` | An empty `<think>` block by default, visible text and one `<tool_call>` block for each call. Function arguments are JSON objects. |
| `tool` | All corresponding `<tool_response>` blocks together, matched by ID and emitted in call order. JSON arrays and objects remain structured. |

The converter refuses incomplete tool exchanges. A completed record ends in a successful assistant reply. For a full-fidelity local backup use `sessions export SESSION_ID --format json` and protect it as carefully as the original profile.

## Generate a dataset

Start with a small file such as the following `prompts.jsonl`.

```jsonl
{"id":"one","prompt":"Describe how a compiler works.","metadata":{"topic":"software"}}
{"id":"two","prompt":"What makes a useful unit test?"}
```

```sh
hermes-dotnet trajectory generate --input prompts.jsonl --output ./run-01 --keep-unreasoned --dry-run
hermes-dotnet trajectory generate --input prompts.jsonl --output ./run-01 --keep-unreasoned
hermes-dotnet trajectory generate --input prompts.jsonl --output ./run-01 --keep-unreasoned --resume
```

`batch generate` is an alias. `--input -` reads stdin. Plain text lines, the `query` and `input` fields, the first human turn of a ShareGPT record and the first user message of a messages array are also accepted. Blank lines are ignored. A supplied `id` and metadata accompany the resulting sample.

The first command validates prompts without sending requests or writing the dataset. Generation uses the current model route. **Each prompt can cause multiple billable requests.** Set `--max-samples N`, `--max-turns N` and `--run-budget SECONDS` to limit the input count, tool rounds and elapsed time per prompt. The native runner processes prompts serially. For each prompt it starts a separate in-memory conversation without profile memory, project instructions, prior sessions or tools. It does not create chat sessions.

To allow only file reads and searches, specify both `--read-only --workspace DIR`. Inspect the chosen directory first. Returned content can reach your provider and the saved samples. The profile's disabled toolsets still apply. The generator offers no terminal, edit, MCP or interactive approval tools.

By default the upstream reasoning filter discards samples without provider reasoning. Use `--keep-unreasoned` for models that supply visible answers only. Filtering is separate from disclosure. Reasoning stays out of retained samples unless you explicitly add `--include-reasoning`.

Use a new or empty output directory. `--batch-size N` controls the maximum records per file, from 1 to 1000 with a default of 50. Large groups are saved early to bound memory use. The directory contains the following files.

| File | Purpose |
| --- | --- |
| `checkpoint.json` | Identifies the model, reasoning choices and tools. A fingerprint checks the endpoint, protocol and workspace without storing their addresses in the checkpoint. |
| `.generation.lock` | Allows a single writer in this directory. The file can remain after the process releases its lock. |
| `batch_*.jsonl` | Completed groups of samples, including small discard markers for the reasoning filter. |
| `trajectories.jsonl` | Combined retained samples with `prompt_index`, metadata, `api_calls`, `toolsets_used`, `tool_stats` and `tool_error_counts`. |

Resume reads the existing batch files and skips already processed occurrences by redacted prompt text, even when the input is reordered. A second occurrence counts as a separate sample. Use a fresh directory when changing the task, metadata, workspace or provider. Prompts differing only in masked values can match each other. Failed requests remain eligible for retry. A graceful interruption saves the completed part of the current group. Rerun with `--resume` to regenerate the combined file from the saved groups. A hard process termination can require repeating the unfinished group.

## Compress long samples

```sh
hermes-dotnet trajectory compress --input ./run-01 --target-max-tokens 8000 --dry-run --json
hermes-dotnet trajectory compress --input ./run-01/trajectories.jsonl \
  --output ./shorter.jsonl --target-max-tokens 8000 --summary-target-tokens 500 \
  --protect-last-n-turns 4 --model SUMMARY_MODEL
```

Use a new output file. Input can be a JSONL file, stdin or a directory. Directory processing prefers `trajectories.jsonl`. If absent, it reads top-level JSONL files in name order. Discard markers are skipped. The recorded model stays unchanged when using a different `--model` for summaries.

The dry run estimates tokens and counts eligible records locally. No summary request is sent. The default target is 15,250 estimated tokens with a summary budget of 750 or one quarter of a smaller target, whichever is less. Counts use the native context estimator and can differ from provider billing.

For each eligible sample the compressor protects the first system, human, assistant and tool turns, plus the final four turns by default. It moves cuts to preserve whole tool exchanges. **The selected text from the middle is sent to the configured model for summarization.** The summary request offers no tools. The output substitutes a human `[CONTEXT SUMMARY]` turn and adds a notice to the system prompt. Reasoning is removed by default. Using `--include-reasoning` can also send existing provider reasoning to the summarizer.

Each output record includes `compression_metrics` with estimated token and turn counts, region bounds, request counts and errors. Short, protected and non-shrinking samples keep their sanitized turns. Some samples still exceed the target. A failed, truncated or refused summary retains the sanitized sample and produces a nonzero exit code. Choose a larger context window if the middle exceeds the configured model capacity. Malformed tool exchanges stop processing and leave the destination unpublished.

Use `--json` for a command summary. The source session and input datasets stay unchanged.

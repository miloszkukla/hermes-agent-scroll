# Assemble and verify local GGUF models in the terminal

Use these commands with model files you already have. Nothing is downloaded or launched. Your default provider stays unchanged.

| File you have | Command |
| --- | --- |
| One standalone text model | `hermes-dotnet local stage FILE.gguf` |
| The first part of a complete numbered set | `hermes-dotnet local merge FIRST_PART` |
| A copy already in one profile | `hermes-dotnet local verify FILE.gguf` |

`hermes-dotnet local catalog` shows an estimated CPU fit for the complete text model. The **assemble first** marker identifies a multi-file build even if the estimate is unknown. A fit estimate or recommendation does not authorize assembly or a launch. The catalog JSON distinguishes `requiresAssembly`, `standalone` and `fitReason`.

## Review a split model

Put all the original parts in one local directory. Keep their published names and verify their provenance. The example uses a profile named `research` and two local files.

```sh
hermes-dotnet --profile research local merge "/data/models/Example-00001-of-00002.gguf"
```

Select only the first part. Hermes finds the other exact numbered names in that directory. A set has 2 to 32 regular files named with five digits for both the part number and count. The first file can contain only metadata. The other parts must contain tensors. The reader requires matching little-endian GGUF v2 or v3 envelopes, split counts, metadata and valid tensor ranges. It checks aggregate headers against 64 MiB and source and output sizes against 1 TiB each. Missing, linked, repeated or inconsistent parts fail review. This workflow does not assemble companion files.

1. Hermes checks and hashes each input, then calculates the exact assembled size and SHA-256 without publishing a file. Large models require several passes. Progress shows the current phase only.
2. Review the selected profile, the full numbered list of source paths, lengths and hashes, the exact destination and its expected hash, and the disk and RAM estimates. The entire review must fit in 64 KiB of UTF-8. Choose a shorter directory name if necessary. Leave space for the output and at least 512 MiB of free space.
3. At the prompt, type the displayed `MERGE` challenge including its six fresh hexadecimal characters. Press Enter without the challenge to decline. The prompt requires an attended terminal with all three streams attached. Redirected streams, `--yes`, buffered answers and an ordinary `yes` cannot authorize a merge. Bracketed paste is ignored by the terminal editor.
4. Hermes rechecks the parts, writes and verifies the assembled model, then publishes a new owner-private file. It leaves the originals in place and refuses to replace an existing destination. Ctrl+C cancels work in progress. A launch still needs a separate [local chat review](LocalTerminal.md).

## Verify a profile copy

```sh
hermes-dotnet --profile research local list
hermes-dotnet --profile research local verify FILE.gguf
hermes-dotnet --profile research local verify FILE.gguf --json
```

Replace `FILE.gguf` with the exact `model-<sha256>-<bytes>.gguf` name printed by `local list` or the full path of a copy in this profile. A bare managed filename always selects the profile copy, even when the working directory contains a file with the same name. Hermes refuses external sources, copies in another profile, renamed files and missing copies. Use the same `--home` and `--profile` selectors as for the original stage or merge.

Listing reads metadata. Verification reads the entire selected copy and checks its length, GGUF structure and SHA-256 against its managed name. It opens no chat database, changes no settings and does not repair or remove damaged files. On success, the JSON object contains `model`, `fileName`, `fileBytes` and `sha256`. Errors go to diagnostics and return a nonzero exit code. A failed verification produces no success record.

A matching digest confirms consistency with the recorded filename. It cannot establish the publisher's identity or detect replacement of both file and name by someone with write access. Compare with a separately trusted source when provenance matters. The [private model library](ModelCatalog.md) is excluded from profile backups. Keep the original parts and checksums.

# Compare and stage local GGUF models

The catalog is offline. It compares seven builds from the [pinned upstream catalog](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/local_runtime/catalog.json) with the CPU memory available on this machine. Browsing the catalog needs no profile, account, model file or installed engine.

If you need a model, open the separate [public model browser](ModelHub.md). **Find online…** fills in a repository name from the catalog. Review the current file list and sizes there. Publishers can change their builds.

```sh
hermes-dotnet local catalog
hermes-dotnet local catalog --json
```

## In the desktop app

1. Type `/local` in a chat on this device. Choose **Model library… → Model catalog** to browse the estimates. Enter part of a name to filter the list.
2. To keep your own file in this profile, return to **Open a local model**. Choose **Browse…** and select a GGUF, then **Copy to profile…**. Check the destination, digest and free space before choosing **Copy file**. Close the setup window to cancel a transfer.
3. Next time choose **Model library… → Profile copies → Use file**. Check the selection with **Inspect file**. On Linux, select an executable and [review the launch](Desktop.md#local-gguf-files) separately. You can also inspect and launch an external file in place.

For a numbered set, use [Assemble parts](DesktopModelAssembly.md). **Verify copy** in **Profile copies** checks the entire selected file. These actions have [terminal equivalents](TerminalModelAssembly.md).

![Model catalog with CPU fit estimates](images/model-catalog.png)

![Copy review showing a synthetic model and digest](images/model-stage.png)

![Selected profile’s local model copies](images/model-library.png)

## Read a recommendation

The estimate uses the native single-sequence text configuration. It counts every byte of the text weights, an f16 key/value cache, recurrent state, computation buffers and runtime overhead. The memory budget is 80% of currently available RAM. A machine whose available memory cannot be verified gets an unknown fit and no automatic selection.

The catalog starts at 65,536 tokens and tries 98,304 and 131,072 if the model and memory budget allow. A model that exceeds the budget at the first step may still work at a smaller context. Use [local inspection](LocalTerminal.md) on your own file for that check. The catalog does not select a chat context or change a provider.

The CPU ranking uses the [upstream recommendation rules](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/local_runtime/catalog.py). It estimates the full set of text weights even when the first part contains only metadata. It excludes manual-only builds, then filters likely fits using a 20-token-per-second estimate based on 105 GB/s of memory bandwidth and the catalog’s active weight fraction. Among the remaining candidates it prefers higher editorial quality, breaking ties in favor of a smaller file. This is a ranking heuristic. No benchmark runs on your machine, and no recommendation is a valid outcome.

| Report field | Meaning |
| --- | --- |
| `state`, `requiredBytes`, `context` | Native CPU estimate at the displayed context. Actual memory use can differ. |
| `standalone`, `requiresAssembly`, `fileCount` | The engine opens one text file. A split set must be assembled before launch. An estimate covers all its parts. |
| `recommendable`, `recommended` | Eligible for ranking, and selected on this machine, respectively. |
| `description`, `validated`, `minimumEngine` | Upstream descriptions, testing and engine requirements. These fields do not certify a file, an installed engine or native support for images. |
| `modelBytes`, `companionBytes` | Combined weight file size, and separately the upstream projector or additional prediction head. The native text estimate excludes companions and optional draft files. |

## Stage a file you already have

```sh
hermes-dotnet local inspect "./weights/example.gguf" --json
hermes-dotnet --profile research local stage "./weights/example.gguf"
hermes-dotnet --profile research local list
hermes-dotnet --profile research local list --json
```

Use an attended terminal for `local stage`. Review the source and destination, SHA-256 digest, file size, disk space and CPU estimate. The command needs an individual affirmative decision. It refuses redirected input or output, `--yes` and launch options. Declining leaves the original in place and creates no copy.

Staging copies a single standalone text GGUF into the selected profile’s private `models` folder. Files outside the catalog are allowed. The command rejects split files, adapters, projectors, draft heads, links and special files. It downloads nothing, runs no model or external executable, and leaves the original intact. Starting a [local chat](LocalTerminal.md) requires its own inspection and launch approval.

The copy must leave at least 512 MiB of verified free space. Inspection reads at most 64 MiB of GGUF header data. The selected file can be up to 1 TiB. Staging reads the source to calculate the review digest, streams the copy in bounded chunks and checks the copy again before publishing it. Large files can take time. Ctrl+C cancels the transfer. Profile pause blocks staging and leaves catalog and listing available.

The final name is `model-<sha256>-<bytes>.gguf`. A successful import publishes the complete file with an exclusive rename. Existing destinations are never overwritten. An interrupted transfer can leave a hidden `.part` file after a crash. It is never listed as a model. Unix model directories use owner-only mode 0700 and copies use 0600. On Windows, keep the profile in a directory with a private access control list.

Use [`local merge FIRST_PART`](SplitStaging.md) to assemble an existing set. Both clients validate the [GGUF layout](SplitFormat.md), calculate the proposed output hash, then request permission to write a private standalone file. A controlled [integration check](CheckModelAssembly.md) exercises the format and launch path with generated weights.

**The filename records the digest at import.** Listing checks the managed filename, size, file identity, permissions and GGUF header. It does not rehash all weights, prove later integrity or test a launch. A same-size edit to tensor data might leave the listing unchanged. Use [`local verify FILE`](ModelIntegrity.md) to read the entire copy. The launch path checks its full digest before review and again before starting the engine. A valid checksum does not authenticate the publisher. Preserve only models you trust. The listing omits source names and absolute paths. Each profile may hold up to 64 managed files, with a scan limit of 512 directory entries. The profile backup excludes this folder.

## Offline verification

The following filters exercise the catalog, staging and terminal workflows with synthetic weights and no model process.

```sh
dotnet test tests/Hermes.Desktop.Tests -c Release --filter FullyQualifiedName~DesktopModelLibrary
dotnet test tests/Hermes.LocalModels.Tests -c Release --filter FullyQualifiedName~LocalModelCatalog
dotnet test tests/Hermes.Application.Tests -c Release --filter FullyQualifiedName~ModelStage
dotnet test tests/Hermes.Cli.Tests -c Release --filter FullyQualifiedName~ModelCatalogCommands
dotnet test tests/Hermes.LocalModels.Tests -c Release --filter FullyQualifiedName~GgufAssembly
dotnet test tests/Hermes.Application.Tests -c Release --filter 'FullyQualifiedName~ModelAssembly|FullyQualifiedName~ModelIntegrity'
```

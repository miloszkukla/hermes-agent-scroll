# Reading public GGUF metadata

A search shows up to 20 public repository names with download and like counts. The search page can omit access flags. Results marked gated or disabled are excluded, as are unsafe names and invalid counts. Search order follows the service. Neither popularity nor a search result establishes that a file is public, usable or safe to run.

Inspecting a repository is a separate choice. Hermes checks the exact owner and repository name, requires explicit public, ungated and enabled status, and pins the selection to a full lowercase 40-digit hexadecimal commit. An additional model ID must agree with the requested name. A repository with no supported text-model candidates can have an empty picker.

The picker shows the largest builds first. A short label such as `Q4_K_M` identifies the apparent quantization when possible. Multiple builds can share a label. Compare the repository, exact paths, sizes, commit and SHA-256 digests before approving a download. Check the publisher and license independently. The same publisher can supply both a file and its digest.

## File selection

A standalone model has a supported `.gguf` filename. A split model needs a complete numbered set in one directory with one unchanged stem. For example, these two names describe one selectable build.

```
pack/example-Q4_K_M-00001-of-00002.gguf
pack/example-Q4_K_M-00002-of-00002.gguf
```

The suffix uses five decimal digits for both the one-based ordinal and total. Hermes orders members by ordinal even when the listing arrives out of order. An incomplete or conflicting family fails the inspection. A broken part is never offered as a standalone substitute. The picker ignores auxiliary files and names indicating projectors, MTP or draft heads, adapters and importance matrices. Filenames are only a preliminary filter. The local GGUF reader validates the actual content after transfer.

Each candidate requires a positive byte count, a matching LFS size and a lowercase 64-digit hexadecimal LFS SHA-256 digest. The Git blob ID and commit identify different data and cannot replace the file digest. An ambiguous member, duplicate path, conflicting directory spelling, incompatible digest field or explicit partial response prevents selection. The parser discards publisher descriptions, links and diagnostic text.

## Limits and estimates

| Item | Limit |
| --- | --- |
| UTF-8 metadata per response | 4 MiB, depth 48, 262,144 JSON tokens |
| Search page | 20 entries |
| Repository files including companions | 4,096 |
| Selectable builds | 256 |
| Split members | 2 to 32 |
| Combined source size per build | 1 TiB |

The RAM estimate adds 4 GiB once to the complete file size and compares that total with the local CPU memory budget. The budget reserves 20% of currently available memory. If the machine cannot report available RAM, the budget stays unknown. The estimate cannot guarantee a successful load. Context length, architecture and runtime overhead matter, and available memory may change.

The metadata parser does no networking, download, model execution or profile update. Its tests use only synthetic byte arrays. Run the focused suite from the repository root with .NET 11.

```sh
DOTNET_PROCESSOR_COUNT=1 dotnet test tests/Hermes.Application.Tests/Hermes.Application.Tests.csproj \
  -c Release -m:1 --disable-build-servers -warnaserror --filter FullyQualifiedName~HubMetadata
```

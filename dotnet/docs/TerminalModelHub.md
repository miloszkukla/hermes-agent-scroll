# Review a public model in the terminal

Use the `local` commands in a private, interactive terminal. The offline [model catalog](TerminalModelAssembly.md) still works without a network connection. These three commands contact Hugging Face only after a separate review for each action.

```sh
hermes-dotnet --profile research local search "tiny gguf"
hermes-dotnet --profile research local remote OWNER/REPO
hermes-dotnet --profile research local download OWNER/REPO Q4/model.gguf
```

Replace the repository and file path with an exact public selection. Keep the same `--home` and `--profile` options when checking the result. Do not enter credentials, signed links or private information. Shell history may retain command arguments.

## Choose a file

- `local search "QUERY"` accepts one argument with 2 to 80 plain characters, starting with an ASCII letter or digit. It displays up to 20 public GGUF matches with download and like counts. No result is opened automatically.
- `local remote OWNER/REPO` requests the public file list. Check the full commit, the exact relative path, file or part count, total size and rough memory estimate. The estimate cannot guarantee a successful launch.
- `local download OWNER/REPO RELATIVE_PATH.gguf` first requests a fresh repository lookup. For split files, supply the listed first part, such as `Q8/model-00001-of-00003.gguf`. The selection is case-sensitive. If the exact path is absent, the operation stops.

Compare the newly displayed commit with the revision you intended to use. Check the publisher and license yourself. The publisher can supply both a third-party file and its SHA-256 digest. A matching digest verifies the transfer but does not establish trust. The Git commit identifies the repository revision. Each file has its own digest.

## Review and cancel

1. Read the operation and selected profile. Each decision appears on a temporary screen. Use an attached foreground terminal with alternate-screen support, at least 72 columns and 14 rows. On Windows this requires an identifiable foreground console window with virtual terminal processing. If the terminal cannot establish foreground ownership, use the desktop model library.
2. On longer reviews, type each displayed `NEXT` challenge to advance one page. Only the fresh `HUB` challenge on the final page can approve the action. Match the displayed letters and numbers and press Enter. Empty input declines. Bracketed paste and old answers cannot authorize another request. A review expires after five minutes. Resizing during a review invalidates it.
3. For a download, check the exact repository revision, all file names, byte lengths and SHA-256 digests, the estimated disk requirement and the memory warning. Approve only the intended build. A split model needs one further review after the parts have arrived. This review includes the exact assembled size, digest and private destination.
4. Press Ctrl+C to cancel. A decline or interruption does not start another request. If the operation ends without a clear result, use `hermes-dotnet --profile research local list` before deciding whether to retry.

A successful publication prints the private path, SHA-256 digest and a `local verify` command for the same profile. [Verify the copy](TerminalModelAssembly.md) before a separate launch. Downloading never selects a chat provider, installs an engine or starts a model.

The commands refuse redirected input, output or diagnostics, automatic approval, machine-readable mode, provider overrides and startup prompts. They have no chat slash-command equivalent. No sign-in or token option is available.

## Offline checks

[Command tests](../tests/Hermes.Cli.Tests/ModelHubCommandsTests.cs) and [approval tests](../tests/Hermes.Cli.Tests/ModelHubReviewTests.cs) use disposable profiles and synthetic operators. They exercise exact selection, a full 32-part review, stale and pasted decisions, terminal ownership, cancellation and safe error output. These fixtures never request real model data.

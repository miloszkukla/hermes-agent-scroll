# Refer to local workspace files

In a private local chat, select a workspace and mention a file or folder in your message. Hermes resolves the path inside that folder, even when your terminal uses Docker or SSH. Chat-only mode can use these explicit references without enabling file tools. An existing chat uses its own selected workspace. A new draft needs an explicit workspace selection.

| Message | What the preview adds |
| --- | --- |
| `Explain @file:src/Parser.cs` | The complete UTF-8 text file |
| `Check @file:src/Parser.cs:42` | Line 42 |
| `Compare @file:"release notes.md":2-6 with @file:docs/guide.md` | Lines 2 through 6 of one file and all of the other |
| `List @folder:src/` | A bounded list of visible paths and file sizes under `src` |
| `What is in @folder:.` | A listing starting at the workspace root |

Use forward slashes and relative paths. Single quotes, double quotes and backticks can enclose paths containing spaces. Line numbers start at 1. Put the line number or inclusive range **after** the closing quote. A range extending past the last line stops at the end of the file. A range starting beyond the file is rejected.

Type `@file:` for files or `@folder:` for directories. A bare name like `@parser` can suggest matches from deeper folders. Selecting a suggestion inserts an explicit reference. Ordinary handles and email addresses remain plain text. Use `\@file:notes.md` to discuss the syntax without attaching the file.

## Review before sending

Read the **local workspace** path and the complete message in the approval prompt. The selected text or listing appears under **Attached Context**. The absolute workspace path in the approval header stays local. Relative filenames, the original message and approved excerpts are part of the chat and can be sent to the model. Folder listings contain names and byte counts only. Think about whether those names are private too.

Approval covers the displayed snapshot. A later change on disk cannot change its contents. To use newer file contents, decline and prepare a fresh preview. References in attached text are never expanded recursively. A rejected selection stops preparation for the whole message. Correct it or remove it before trying again.

The original transcript keeps the approved excerpts. General chat replay and compaction can include them. Hermes removes the attached section before selecting quoted user corrections, [learning review excerpts](Learning.md) or source passages for an optional [history summary](History.md). The assistant may still quote a file in its own replies.

Hermes checks paths against its workspace file policy and excludes linked files and directories, special files, credentials, profile storage, local application data and hidden entries. Absolute paths, parent traversal and network paths are unsupported. Folder discovery filters generated directories and follows supported nested `.gitignore` rules. Unsafe control characters, apparent attempts to override instructions and recognized secrets can block an excerpt. These checks cannot identify all private data. Inspect the exact preview before approving.

## Limits

- A message can refer to up to 16 files or folders. The combined attached section, including labels and quoting, is limited to 64 KiB of UTF-8.
- Hermes warns above one quarter of the model's context window and refuses references above half. The message and references must also fit the estimated input allowance. The model's actual tokenizer and earlier conversation can further limit space.
- A line range can read through at most 4 MiB of the file. The combined scan allowance for file contents and ignore rules is 8 MiB. Short ranges near the beginning can work in a much larger file.
- A folder preview shows at most 200 entries. A scan visits up to 4,096 entries and descends up to 12 subdirectories. It checks a five-second time budget between entries. A limited listing ends with `[Listing limited]`. Suggestions return at most 20 paths.
- Use this syntax for plain text and folder listings. Choose ordinary attachments for supported images or documents.

## Client integration

Use `AgentHost.ReviewWorkspaceInputAsync` for interactive sends. It binds the approved message to its destination and returns a single-use `ReviewedWorkspaceInput`. Show the approval request without truncation. The lower-level `PreviewWorkspaceReferencesAsync` only prepares a local snapshot.

Never rerun reference parsing on a stored payload, an assistant response, a tool result or an automatic prompt. For an explicit retry of an existing snapshot, use the saved-message review path. To edit an existing message, use `AttachedContext.Original` to get its editable text and request a fresh preview. Recognizing a separator with `AttachedContext.IsExpanded` establishes no permission to send.

`AgentHost.SuggestWorkspaceReferencesAsync` returns the replacement `Text` and the `Start` and `Length` of the span to replace. Discard outdated results if the input, cursor, local workspace or selected chat changes.

The syntax follows the upstream [context references](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/context_references.py) and [path completion](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tui_gateway/methods_complete.py). The native workspace reader handles `@file:` and `@folder:`. It never evaluates Git, URL or plugin references.

Run the offline fixtures with `dotnet test tests/Hermes.Application.Tests --filter FullyQualifiedName~WorkspaceReferencesTests`.

# Choosing an assistant response to copy

In an attended local private chat, use `/copy` for the latest saved assistant text or `/copy 2` for the second assistant response. Use an active chat. Archived chats, shared API sessions and conversations in other profiles are unavailable to this command.

**Check the response before copying it.** Visible answers can repeat credentials, personal information or file contents. Clipboard history and device synchronization may retain them. See [Terminal clipboard](TerminalClipboard.md) for terminal requirements, image paste and transfer limits.

## How numbering works

Hermes counts visible assistant rows from 1, starting at the beginning of the conversation. The count includes earlier replies kept behind a summary, even when they are outside the current screen. User prompts, system messages, tool results and hidden summaries never consume a number. The command reads the saved conversation without changing it or its draft.

| Number | Saved assistant row | Result |
| --- | --- | --- |
| 1 | “I’ll check the file.” | `/copy 1` selects this text |
| 2 | A tool call with no visible text | `/copy 2` reports no copyable text |
| 3 | “The file contains 12 entries.” | `/copy` selects this answer |
| 4 | A failed-turn notice | `/copy 4` selects the notice explicitly |

Bare `/copy` skips empty rows, failed replies and recognized interruption notices. A numbered request selects only the specified row. It never substitutes another answer. A reply still streaming is unavailable until it has been saved.

## What is included

The selector reads assistant text only. It excludes separate reasoning fields, tool arguments, attachment data and expanded context. It also removes recognized inline thinking and tool-call blocks while retaining literal code examples and line breaks. It does not generally redact text the assistant wrote.

New imports keep structured assistant text separate from thinking, tool and metadata fields. Older imports may already have flattened those fields into ordinary text. Hermes cannot reliably separate them afterwards. Review older replies before copying them.

Each candidate is limited to 1 MiB of stored UTF-8 text, including inline markup. The latest-answer search checks at most 1,024 nonempty candidates and 8 MiB of text. If a candidate is too large, or the search reaches a limit, use a specific response number to select a smaller answer. Hermes reports the limit without copying a truncated answer.

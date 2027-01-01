# Save a reviewed conversation

Use `/save` in an interactive private local chat to create a shareable transcript. The terminal runs this operation locally without asking a model. Choose a terminal where other people and log collectors cannot see the preview.

```text
/save
/save md "Release notes.md" --redact
/save json
/save html ~/Documents/meeting.html redact
```

Bare `/save` shows usage. Choose Markdown (`md` or `markdown`), JSON (`json` or `snapshot`) or standalone offline `html`. The JSON file contains a readable transcript. For restoring a profile, use a [backup](Backup.md).

1. Check the absolute destination, format, byte count, message count and omitted items.
2. Review all the text between the file preview markers. If the file contains terminal controls, the preview shows a JSON-escaped representation.
3. Answer the fresh `Allow once?` question. `--yes` cannot approve this write. A decline leaves the destination and current draft untouched.

The saved bytes are the reviewed UTF-8 content. An existing filename, a changed source or an unsafe destination prevents publication. Review again after resolving the conflict.

## Files and privacy

Omitting the filename creates a unique name under `sessions/saved` in this profile. A supplied relative filename resolves from the terminal's working directory. Choose an existing ordinary local directory. Use `.md`, `.markdown`, `.json`, `.html` or `.htm` to match the selected format. Parent traversal, links, hidden filenames, protected instructions and arbitrary profile destinations are rejected.

Only committed user and assistant messages are included. System instructions, hidden reasoning fields, tool arguments and results, attachment names and bytes, expanded workspace excerpts, queued inputs and drafts stay out. Text that an assistant or user copied into an ordinary message may still be sensitive. Hermes masks known configured credentials. `redact` and `--redact` request additional scanning. Review every file before sharing it.

The preview accepts up to 10,000 visible stored rows, 4 MiB of source text, 64 MiB of tool and attachment metadata and 8 MiB of rendered UTF-8. Exceeding a limit stops the export. An empty chat, an API-managed chat, a connected gateway or a standalone GGUF session cannot use this private terminal workflow.

See [conversation selection](TerminalSessions.md) and [reviewed workspace input](TerminalReferences.md).

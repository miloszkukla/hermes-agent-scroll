# Back up and restore a native agent

A backup holds one native Hermes profile. Restore creates a fresh profile under the name you choose. It leaves existing profiles in place. To bring in an original Python Hermes home, use [migration](Migration.md).

**The ZIP is unencrypted.** Keep it in a private folder on a trusted device. Chats, tool results, drafts, attached files, instructions and routine outputs can contain passwords, tokens or personal information. The backup omits designated credential stores. It does no general content redaction. Only restore archives whose source you trust.

## Desktop

1. Open **Agents** and select **Back up this agent…** or **Restore a backup…**. You can also use **Ctrl+K**, `/backup` or `/restore`.
2. Select **Browse…** or type the full archive path. For a restore, enter a new profile name.
3. Choose **Preview**. Check **Review backup** or **Review restore** for paths, file counts, conversation and queue counts, unsent local attachments, projects, tasks, routines, guides and warnings.
4. Choose **Create backup** or **Restore agent**. **Switch** opens the newly restored profile.

The desktop includes saved local draft attachments and a snapshot of unsent attachments in the window creating the backup. **Other open windows cannot contribute their in-memory drafts.** To include them, close those windows and choose **Save and close** before previewing. The CLI can include only drafts already saved on disk.

## Command line

These examples use an existing profile named `work`. Choose a new ZIP filename in an existing folder outside the native `profiles` directory. Both commands preview by default.

```sh
hermes-dotnet -p work backup ./work.zip
hermes-dotnet -p work backup ./work.zip --apply

hermes-dotnet restore ./work.zip --name recovered
hermes-dotnet restore ./work.zip --name recovered --apply
hermes-dotnet -p recovered sessions list
```

Use `--home ROOT` before the command to select another native profile root. Use `--json` for a machine-readable inventory. It includes local paths and filenames. The preview leaves the output ZIP and new profile absent. Each `--apply` invocation inspects the data again before writing. If a change invalidates that inspection, run the preview again.

`backup export FILE.zip` and `backup --output FILE.zip` also create backups with `--apply`. `backup restore FILE.zip --name NAME` and `restore --input FILE.zip --name NAME` accept the same restore options. See [CLI](CLI.md).

## Included data

| Section | What survives |
| --- | --- |
| Conversations | Live conversations from the selected profile, including branches, archived chats, pins, timestamps, full transcripts, hidden prompts, compaction state, tool traces, saved reasoning, attachments, drafts, usage totals and review progress. Search indexes are rebuilt. |
| Desktop drafts | Unsent local attachments for the new-chat composer and included conversations, with the unconfirmed-submission warning preserved. They reopen once in their original composers. Check the conversation before resending. |
| Held queue | Unsent inputs and embedded attachments stay in their original order. They require a separate action to send. |
| Projects | Names, labels, descriptions, archive state and saved folder paths. Workspace paths on conversations remain available for browsing. Check paths before opening a folder on another machine. |
| Board | Tasks, dependencies, comments and event history, with existing statuses. |
| Routines | Schedules, prompts and run history. The inbox keeps links to included conversations. Earlier database versions rebuild historical inbox records as read. Running jobs become interrupted in the copy. |
| Identity and memory | `SOUL.md`, the profile scratch draft `draft.md`, `memories/USER.md` and `memories/MEMORY.md` when present. |
| Skills | Valid `skills/NAME/SKILL.md` and `skills/CATEGORY/NAME/SKILL.md` guides. Only the guide text is portable. Review dependencies before using a restored guide. |
| [Skill bundles](SkillBundles.md) | Local `skill-bundles/*.yaml` and `skill-bundles/*.yml` definitions retain their filenames, ordered members, instructions and comments. Descriptions and notes can be private. Restoring a bundle never invokes it or installs missing guides. |
| Settings | Built-in provider preset, its standard credential variable name and model, context and output limits, tool-round limit, effort, vision capability, instructions, disabled toolsets, theme, artwork, skin, accent, chat font, text size and Enter behavior. A custom endpoint falls back to local Ollama with no selected model. |

If present, `skills/.usage.json` is rebuilt for available profile and bundled guides. The [Star Map](Starmap.md) keeps use, view, patch and patch-generation counts, creation and activity dates, last use, view and edit dates, recognized creator, source, state and boolean pin or agent-creation flags. Archived, external, missing and mismatched guides and arbitrary fields are omitted. A malformed or oversized ledger stops the operation.

The [skill curator](Curator.md) keeps its pause setting, personal pins, archived packages, receipts and pending moves in the original profile. Restore marks guides previously attributed to `agent` as `import`. This protects them from archival even when their personal pins are unavailable. Usage counts and the ledger’s own pin and agent-creation flags remain intact.

The preview counts bundles separately from guides. Up to 256 definitions of 32 KiB each are supported, with 1–16 members per bundle. Links, unsafe or conflicting filenames, duplicate commands, built-in command names, malformed YAML and detected credentials stop the operation. Desktop export checks the current window’s temporary key in addition to the profile’s configured credentials. Review the files for other sensitive text, correct any issues and preview again. Archives without bundles still restore normally.

## Exclusions and startup behavior

- No environment values, `.env`, credentials, login state, account caches, custom key variables, custom provider URLs or remote agent routes are carried over.
- Messaging journals, delivery receipts, sender profiles, bot configuration, gateways, MCP servers, SSH, Docker, subagent and media routes and code integrations stay outside the archive.
- Chats created by the API are part of conversation history. The restored copies are private. The network registry, API and webhook settings, saved gateway addresses, fallback destinations and custom prices stay out of the archive.
- Provider confirmations and permission to refresh an existing chat from live profile notes stay local. The archive excludes rows from `session_routes` and `local_prompts`. Confirm the provider before resuming a restored conversation. Saved memory files transfer, but existing chats do not automatically acquire their current contents.
- Session retention stays off for a restored conversation database. The archive keeps chats and their archived status, while excluding deletion approvals, activation and run records, eligibility history, owner proofs and leases. Opening or re-archiving a restored chat cannot enroll it in automatic deletion. Older v1 and v2 conversation databases restore with the same protection.
- Standing goals and recurring chat loops stay local. No rows from `session_goals` or `session_loops` transfer. A restored chat cannot resume a saved timer or interrupted run. Previously sent prompts and replies can still appear in its transcript.
- The [private write inbox](WriteInboxStorage.md), its approval settings and publication records stay local. A restored profile starts with both inbox modes off. Published notes, eligible guides and any related conversation text or tool calls still follow the inclusion rules above.
- No gateway drafts, room drafts or draft workspace bindings are included. The archive stores validated attachments in `local-drafts.json`. It never contains the shared `desktop-drafts.db` or `draft-workspace.json`. Restored attachments receive new activity timestamps. A saved draft without a matching chat in this profile is omitted with a warning. A conflicting draft in two windows stops the backup so you can resolve it.
- Workspace contents, skill scripts, templates, references, assets, other supporting files, logs, locks, caches, runtime files, generated exports and other files outside the listed sections are excluded.
- Restored access starts in **Chat** mode. The default workspace and last open chat are cleared. Tool search, automatic project-file reading, learning reviews, recall summaries and missed-run catch-up start off.
- Routines are paused. Scheduled workspace and destination settings are removed and catch-up is off for each routine. Review prompts and older results before enabling a routine or configuring delivery again.
- The backup does not run guides, start agents, send messages or contact a model. Review the identity, memory, instructions and conversation history before sending a prompt from the recovered profile. Reconfigure credentials and integrations separately.

## Consistency, format and limits

Each SQLite database is read in its own transaction, including committed changes in the write-ahead log. The writer copies live rows into fresh native schemas. Deleted pages, search-index internals and database sidecars are excluded. Transactions do not span separate databases or Markdown files. Pause editing, ongoing turns and scheduled work when you need a single point in time across the whole profile.

The native `hermes-dotnet-profile-v1` ZIP contains `manifest.json` with the source profile, paths, lengths and SHA-256 digests. These detect corruption. Anyone who can replace the archive can also replace its manifest. Restore checks the archive twice, rejects unexpected files and database objects, and rebuilds the selected data in a staging directory. Final publication uses a move into a previously unused name. A changed archive requires a new inspection.

Use ordinary files and directories without links. The ZIP is created with owner-only permissions on Unix. Preview and restore need temporary disk space for extracted and rebuilt data. Allow room for multiple uncompressed copies. Limits are 4,096 payload files, 1 GiB of payload data, 512 MiB per database and 64 MiB combined for Markdown documents. Individual guide and memory files may be up to 256 KiB each, settings and identity up to 1 MiB each, the usage ledger up to 2 MiB and the scratch draft up to 4 MiB. The ledger accepts up to 8,192 records. Unsupported guide formats or platforms require attention before retrying.

Local desktop drafts allow up to 512 records and 64 MiB combined after encoding. Each draft can include up to five attachments. Each UTF-8 text attachment may contain up to 256 KiB and each PNG, JPEG, GIF or WebP up to 5 MiB. Restoring places the attachments in the local draft store. Nothing is sent or added to the queue.

## Offline verification

Run `dotnet test tests/Hermes.Backup.Tests` from the repository root. Tests use disposable profiles and synthetic data, including committed WAL changes, a renamed restore, suppressed job delivery, damaged archives, changed previews and links.

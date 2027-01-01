# Conversation storage and recovery

Each native profile stores local chats in `profiles/<name>/conversations.db` under the native data root. Desktop and CLI clients using the same profile share the file. The SQLite database includes message text, attachment data, tool calls and results, drafts, held inputs, token counts and the [project library](Projects.md). Keep this directory private. The database and plaintext exports can contain confidential material.

## Resuming a chat

Use `hermes-dotnet -p work sessions list` to find a chat and `hermes-dotnet -p work chat -r SESSION_ID` to resume it. Use the same `--home` value as the desktop when using a custom data root.

| Action | What survives |
| --- | --- |
| Pin or archive | The chat keeps its messages and usage. Archived chats are listed separately. Use `sessions list --archived` and `sessions restore SESSION_ID` to return one to the active list. |
| Branch | The new chat has its own ID, visible history through the selected boundary and separate usage totals. Editing or retrying on a branch leaves the original intact. |
| Compress | A hidden handoff replaces older turns for model replay. You can still read and search the original messages. |
| Hold input | Text, attachments and order survive a restart. Editing gives an item a new ID. If another window changes the queue, review the new order before sending. Only the approved first item can be sent. Its removal, message and initial chat title commit together. |
| Delete | The chat, its queued inputs and its usage are removed. A separate branch retains its own messages. Restore from an earlier [backup](Backup.md) to a fresh profile if necessary. |

Hermes commits a turn in steps. A saved user message proves that the input was recorded. After an interruption, check the last saved reply and the actual state of any external action before retrying. An interrupted tool can have performed work before its result reached the database.

## Names and private chat selection

Use `/new Release notes` to create a named chat and `/title Release checklist` to rename the current chat. These commands do not call a model. Titles can contain up to 100 Unicode characters. Hermes folds repeated whitespace, rejects hidden controls and checks names without regard to case. Archived private chats keep their names. Restore or rename the existing chat if a name is taken.

An unnamed chat gets a title from its first committed message. Hermes adds a suffix such as `#2` when the suggested name is taken. An explicit `/new New chat` keeps that literal name, even after a restart or a [profile restore](Backup.md). An older database cannot distinguish a previously unnamed placeholder from that same literal title before its first message.

Use `/resume` to browse active private chats, `/resume search release` to search titles and visible dialogue, or `/resume latest` to open the most recently active one. You can also supply a full ID, a unique ID prefix or an exact name. A full ID always selects by ID, even when a chat has a matching title. When old or imported titles overlap, choose a displayed entry or use the full ID. The picker excludes archived and API-managed chats, drafts, held inputs, hidden summaries, system instructions and attachment data.

The private picker orders chats by recent activity. Numbers refer to entries on the displayed page. If a chat changes while the picker is open, refresh the list before choosing it again. A saved draft alone keeps the choice valid and opening it reads the latest draft. In another terminal, `hermes-dotnet -p work chat -c "Release checklist" --create-if-missing` opens that name or creates it once, even if a second client asks at the same time.

## Named branches

`/branch Alternative` and `/fork Alternative` create an independent chat from the current conversation. Omit the name to get a numbered title. A leading `--here` is accepted. For a specific cutoff, use `hermes-dotnet -p work sessions branch SESSION_ID --through SEQUENCE --name Alternative`.

A named branch retains the visible messages, attachments, model, workspace and compacted replay through the selected point. If a cutoff falls inside a summary, the branch replays the original messages up to the cutoff. This keeps later information out of earlier branches. A cutoff cannot split a tool exchange. The source keeps its draft, queue, usage, goals and jobs. The new chat has its own IDs, empty draft and independent usage totals.

Private branches keep the original provider binding. A local copy of a shared chat requires a separate provider review before sending. Private chats cannot become API-managed branches.

## Standing goals

A goal belongs to one active private chat. Resuming uses the remaining turns unless the budget ran out or you approve a new limit. Each turn counts before dispatch, so an interrupted turn still contributes to the lifetime total. Changing the budget resets the current count and preserves the total and the last saved answer.

Restarting Hermes never resumes a goal automatically. Check the last reply and any tool effects before approving another run. A held input blocks further turns until you review the queue. A stale client cannot apply an older decision after another client has paused, changed or cleared the goal.

Branches, exports and portable backups omit the goal record and its permission to run. Prompts and replies already saved as messages stay in the transcript. Deleting a chat deletes its goal.

## Recurring chat loops

A chat can keep both a goal and a loop. Only one can run at a time. Review queued input first. Each tick counts before dispatch, and a delayed first tick waits for the selected interval. Other ticks are scheduled from the end of the last turn. Self-paced loops wait one minute at first and double the delay for repeated reports, up to 15 minutes. A changed report resets the delay. Changes to ordinary clock times, dates or durations alone do not reset it.

After an interruption, inspect the chat before resuming. No saved timer can start work on its own. Resuming after a charged tick waits five seconds and keeps the remaining budget. Missed intervals never accumulate. A loop with no remaining ticks needs a new schedule and approval. Reaching the limit does not establish that the stop condition was met.

Clearing a loop or deleting its chat revokes its schedule. Branches, exports and portable backups omit loop state, including waiting timers and interrupted ticks. Already sent prompts and replies remain part of the chat history.

## Background tasks and reviews

In a private chat, `/bg` starts a separate task and `/review` uses an approved snapshot of recent dialogue. A new reply in the foreground does not change that snapshot. Removing or replacing reviewed messages before approval requires a fresh review. Neither command appends a prompt, tool result or answer to the parent conversation.

Each private chat can have two active jobs across all local windows and terminals. The chat keeps the latest 50 finished receipts. A receipt shows the job ID, kind, status, model, timing, reported tokens and request count. A successful job may also retain a redacted finding of up to 32 KiB of UTF-8 text. Hermes masks known credentials and paths, with a narrow exception for simple relative source references such as `src/Foo.cs:42`. Findings can still contain sensitive project information. Keep the profile directory private.

From any local client using the same profile, you can inspect a private job or request a stop by its exact chat and task IDs. The original owner handles cancellation and reports completion. An active provider keeps its slot until it exits, even if it ignores the stop request. A stop request withholds a late answer. Archiving the chat from any window stops its active jobs, even if you immediately restore the chat. When the original marker confirms an owner has exited, the next lookup marks its unfinished work interrupted and leaves other owners' jobs running. See [recovering interrupted operations](OperationRecovery.md) for missing markers and version-one upgrades. Opening the chat never repeats a job. Check the last result before starting another request.

Reported usage is added to the parent chat and its [usage history](Usage.md) even when a job is later cancelled or its receipt expires. A provider may have processed a request before the app received usage. An unsafe model label is withheld and its tokens remain unpriced.

Deleting the chat removes its receipts. Search, model replay, branches, exports and portable backups exclude job receipts and findings. An API-managed chat has a separate limit of one active side job and no private job history. Its short-lived reservation stores no prompt or response. A random operation ID remains until the chat is deleted so the server can reject duplicate admissions.

## Reading a large transcript

The local history window starts with the newest messages. Earlier pages stay in chronological order, even while another client appends replies. Compaction leaves the original visible messages in place. Summaries and imported system prefixes used only for model replay never appear as extra rows.

The .NET API `SessionStore.HistoryPage(id)` defaults to 80 rows and 3 MiB. A caller may request 1–500 rows and a byte budget from 128 bytes to 32 MiB. The budget counts UTF-8 message fields and stored JSON, including attachments and any tool arguments recovered for a result at the start of the page. It excludes session metadata and the overhead of encoding a network response.

| Reader action | API |
| --- | --- |
| Load earlier messages | When `HasOlder` is true, pass `beforeSequence: page.FirstSequence`. |
| Load later messages | Pass `afterSequence: page.LastSequence`. Continue while `HasNewer` is true. |
| Read from the beginning | Start with `oldest: true`. Keep that option for resets. |
| Open a specific row | `HistoryAround(id, sequence)` starts at that visible row or returns `null` if it is unavailable. |
| Find text | `FindMessages(id, query)` searches visible user, assistant and tool output, newest first. A literal query of up to 256 characters matches regardless of case. Each matching message contributes one excerpt. |

Use the same profile, chat and view for each request. By default a cursor excludes its row. Use `includeBoundary: true` to include an earlier snapshot's anchor when resuming. `conversationOnly: true` restricts rows, cursors and counts to user, assistant and tool messages. A vanished or invalid cursor returns a fresh page with `Reset` set. A missing chat returns `null`.

A row larger than the whole budget gets a short preview at its own sequence. `PreviewSequences` identifies these rows. Use `Message(id, sequence)` to load a full visible message before editing or resending it. This explicit read can load large attachments. The full transcript and model replay methods remain independent of the display window.

## Following a chat from another client

The .NET method `SessionStore.Observe(id)` reads the current chat details and visible history together. Pass its `LastSequence` into `Observe(id, lastSequence)` to read only subsequent visible messages. An idle read can still return a new title, draft, archive flag or usage total. Older attachments stay in SQLite. Sequence numbers are shared across chats, so gaps are normal.

Use the cursor with the same profile and conversation. A missing chat returns `null`. If a positive cursor is no longer visible in this chat, `Reset` is true and the result replaces the whole view. Compaction leaves the original visible messages in place. Hidden summaries cannot become cursors. A branch starts a separate history.

Clients should also compare their previous message count plus the received rows with `Session.MessageCount`. A mismatch calls for a fresh read from zero. The cursor identifies a single row. In-place edits by external database writers are unsupported.

## Saving a private transcript

Use `/save md`, `/save json` or `/save html` in a private local chat. You can add a new filename and a final `redact` option, for example `/save html "release notes.html" redact`. Review the destination and file contents before you approve. A changed conversation requires a fresh preview. Without a filename, the file goes under `sessions/saved` in this profile. Profile backups exclude that directory.

All three formats include committed user and assistant text, including messages retained through compaction. The JSON is a transcript for sharing. Tool arguments and results, embedded media, expanded file contents, internal prompts, separate reasoning fields, drafts and pending messages stay out of the file.

An imported assistant reply can contain private text between tags such as `<think>` and `</think>`. Saving removes recognized thinking blocks before preview, even without `redact`. Tag names are case-insensitive and opening tags may have attributes. Supported names include `think`, `thinking`, `reasoning`, `thought`, `reasoning_scratchpad`, `mm:think`, `思考`, `反思`, `推理` and `推敲`.

An unclosed opening tag hides the rest of that assistant reply, even in the middle of a sentence. Literal user text, quoted examples, inline code and fenced code remain visible. Saving leaves the original stored messages unchanged.

Configured credentials are masked. The optional scan catches additional credential patterns. Check the preview for confidential text, especially unmarked reasoning or private details repeated in an answer.

## Importing Python Hermes history

To copy conversations into the current native profile, use a trusted source file.

```sh
hermes-dotnet -p work sessions import-hermes ./state.db
hermes-dotnet -p work sessions import-hermes ./state.db ORIGINAL_SESSION_ID
hermes-dotnet -p work sessions import ./conversation.json
```

Choose one command. Repeating an import creates additional chats with new IDs. Branch links are restored only between parents and children imported together. Imported histories exclude original system and developer prompts. The default leaves workspace paths detached. Direct imports may retain reasoning, embedded media, tool arguments and other sensitive text. For a fresh profile with text redaction and a preview, use [profile migration](Migration.md).

Leave the matching `state.db-wal` beside `state.db` when one is present. It can contain committed messages absent from the main file. Both import paths copy these files to private temporary storage, recheck the original bytes and open only the copy in SQLite. They never require the original shared index, `state.db-shm`. Close the source app cleanly and retry if a rollback journal is outstanding or the source changes while being copied. Keep enough free space for the copy and the new chats.

The importer reads compacted generations by logical message ID when available. It keeps distinct live occurrences, suppresses superseded copies and omits archived messages withdrawn by a later rewind. A summary can share its original message's ID. In that case the transcript keeps the original and replay uses the handoff. Legacy records without IDs can use their recorded display slots. Equal text alone never causes a message to be dropped.

Profile migration checks selected conversation rows during preview. A message error identifies the conversation number in chronological order among non-hidden sessions and the source message row. Check the original or export just the conversations you need from it. `migrate ... --no-sessions` copies other selected profile data independently.

## When the database moves or is replaced

Close all clients before moving a profile. Keep the database and its associated SQLite files together. For transfers, prefer [Back up this agent](Backup.md) and restore to an unused profile name. Use ordinary local files without symbolic links or hard links.

An open client checks the database's filesystem identity before a transaction and before committing. If the file disappears, is replaced or can no longer be identified, that handle stops accepting reads and writes. Moving the old file back does not reactivate the handle. Newly committed changes from another client using the same database are allowed.

1. Pause work in other windows and save any unsent text somewhere private.
2. Close the affected clients. Confirm that the intended profile directory and database are present. Avoid starting Hermes at an empty location, where a new database can be created.
3. Reopen the profile and inspect the conversation, held inputs and any tool effects before sending another prompt.
4. If the files are damaged, keep them intact and recover a known-good backup into a new profile.

The guard prevents continued use of a detached database. It cannot recover text that never committed, repair a corrupt file or reconstruct missing WAL data. Hermes does not automatically resend interrupted inputs or install a replacement database over a live profile.

# Behavioral parity review

The comparison starts at [the first native port, 135a87ad](https://github.com/miloszkukla/hermes-agent-scroll/commit/135a87ad5158393e2ef7a8d007c1d3a1c9466305) and uses [main at 3adeaf68](https://github.com/miloszkukla/hermes-agent-scroll/tree/3adeaf6889d7de273a430f43b72c1df0ed474d2e/) as its source of truth. This is the Hermes Agent main branch. The separate Scroll branch is outside scope.

The most consequential gaps affected which service receives a conversation, whether a second editor can destroy work, and whether an incomplete streamed tool request can trigger an action. This pass addresses those paths first. The native UI and terminal share a profile and a transcript. They still have distinct local turn owners. For a common live owner, use an explicitly connected gateway.

The [slash-command comparison](CommandParity.md) maps all 91 built-ins and 16 aliases to their desktop and terminal handlers. A shared spelling can still have a different scope.

## How to read the findings

Each section identifies a source behavior, the problem found in the initial port, the implemented change and an acceptance check. The checks are native test files under `tests/Hermes.<area>.Tests` unless otherwise indicated. They distinguish observable results from implementation choices. [Verification](Verification.md) identifies the release build and the checks that ran. [Port coverage](Port.md) covers the broader product surface, dependencies and platform boundaries. Passing a fixture is evidence for that scenario, and does not establish support for all models, operating systems or plugins.

## Highest priority

### Sending old history to a new provider

The [desktop model confirmation tests](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/apps/desktop/src/api/canonical-model-confirm.test.tsx) exercise explicit model changes. The first native port stored a model ID in each chat and took its endpoint from the current profile. Editing the endpoint could silently change the recipient of an older chat.

New private chats bind the endpoint, protocol and name of the credential variable. The database stores a fingerprint and a display origin. Keys are excluded. Switching a chat to a different destination requires a review, and the next send is a separate action. The guard covers normal turns, saved queues, live compression and learning. An imported history, restored history or private copy without a known destination requires a first review. A local compression preview remains available. A reviewed fallback also requires its own permission.

**Check** · Open two chats, change the route, approve only the first one and branch the second. Both the second chat and its branch must stay blocked. Reject stale confirmation after a concurrent model or history change. See `Application/ChatProviderTests.cs`, `Cli/SessionModelTests.cs`, `Desktop/ProviderReviewTests.cs` and `Backup/BackupPromptTests.cs`.

### Draft loss between windows

The [composer persistence scenarios](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/apps/desktop/src/app/chat/composer/hooks/use-composer-draft.persist-window.test.tsx) cover restoring unsent input. The first native port could replace an existing chat’s draft on an autosave or clear a newer draft after the first sender submitted its message.

The native writer now compares the previously observed text inside the transaction. A mismatch keeps both versions available for review. The comparison checks the saved version again when you choose. If another client deletes the chat, you can move just the draft and attachments into a new private chat.

**Check** · Edit in two windows, edit again while comparing, send while the other window saves, then delete a chat with unsent work. The newer text must survive, and recovery must copy no transcript rows. See `Desktop/ConcurrentDraftTests.cs` and `Desktop/LocalObservationTests.cs`.

### Incomplete tool streams and provider-only state

Main has [provider-specific history helpers](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/chat_completion_helpers.py) and a [reasoning scrubber](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/think_scrubber.py). The original native implementation could convert a truncated stream into a complete-looking tool call or conflate calls when a stream omitted an index. It also dropped some provider-issued continuation data.

The runtime checks terminal events, call identity and argument completeness before dispatch. Provider-only replay data uses bounded transient state with matching turn and route checks. It is separate from the durable transcript. The [runtime guide](../src/Hermes.Runtime/README.md) lists the protocol-specific cases and limits.

**Check** · End a stream before the final call boundary, reuse a call ID in concurrent turns and switch providers between turns. Incomplete calls must not execute. Private continuation data must not cross runs. See `Runtime/ToolStreamCompletionTests.cs`, `Runtime/ReasoningReplayTests.cs` and `Runtime/ReplayIsolationTests.cs`.

### Imported history and local database replacement

Main can [rewind a logical conversation](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tests/persistence_sqlite/conversation_store/test_composite_carrier_rewind.py). The earlier importer could materialize superseded rows or create sidecar files while opening a source database. An open native database handle could also keep writing after another process replaced the path.

Import and preview now inspect an isolated snapshot and honor logical display order. Native writers check database identity and stop when the file is replaced. See [storage and recovery](Storage.md) for what to do when a file moves.

**Check** · Import a source with a WAL and no shared-memory sidecar, compare source checksums, and verify rewound rows stay absent. Replace the native database while an older handle is open and verify the replacement survives. See `Storage/RecoveryTests.cs` and the migration suite.

## Conversation continuity

| Workflow and upstream evidence | What changed | Acceptance check |
| --- | --- | --- |
| [Resumed task plans](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tests/gateway/test_resume_todo_state.py) | The local plan previously lived in a tool object. Reconstruct the latest successful plan from stored tool receipts, including legacy names and the single-call bridge. An explicit clear supersedes older revisions. Connected chats follow owner snapshots and updates. | Restart, change permissions, compact, fork and clear. Check `Application/SessionPlanTests.cs`, `SessionServer/TodoSnapshotTests.cs` and `Desktop/GatewayActivityTests.cs`. |
| [Multiple viewers](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/apps/desktop/src/api/canonical-reconnect-replay-owner.test.ts) | The sidebar refreshed but an open local transcript could remain stale. Visible panes now read committed deltas from a consistent database snapshot, show when a peer owns the chat and keep the composer independent. Archive, delete and model changes respect turn ownership. | Use a CLI or second host during a desktop chat. Each committed row appears once. A second sender cannot take over an active turn. Check `Storage/ObservationTests.cs` and `Desktop/LocalObservationTests.cs`. |
| [Scheduled deliveries](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tests/cron/test_cron_inbox_delivery.py) | The desktop previously offered only a local routine inbox. A connected client can inspect the gateway’s own results, open the matching conversation and change shared read status. The native server checks the job run, session registry and workspace. | Read a result in one client and reopen it in another. An unrelated private chat stays inaccessible. Check `Server/JobInboxTests.cs` and `Gateway/ActivityTests.cs`. |
| [Messaging resume](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tests/gateway/test_resume_command.py) | The native adapters kept only the current route selection. Named conversations, a recent list, resume and private branches now use the same sender, room and thread as the original chat. | Restart the bot, switch by title or number and try another sender or topic. Check `Messaging/ConversationControlTests.cs` and `Messaging/ConversationIndexTests.cs`. Old journals can restore only the selection they actually recorded. |
| [Skill bundles](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/skill_bundles.py) | [Named aliases](SkillBundles.md) now preserve guide order across clients and backups, distinguish missing or disabled members and require review before sending. The native command does not execute preprocessing hooks. | Test a colliding guide, change a member during review and retry. Check `Desktop/BundleTests.cs`, `Application/SkillBundleTests.cs` and `Backup/BackupBundleTests.cs`. |
| [Low-disk reminders](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/prune_advisor.py) | Both [desktop](Desktop.md#manage-archived-history) and [terminal](TerminalRetention.md) support `/autoprune`, including the seven-day snooze and the upstream low-space thresholds. [Native retention](Retention.md) requires explicit approval in a fresh database. A daily startup check considers only eligible private chats archived after activation and inactive for at least 90 days. No automatic sweep of old imports, active chats or linked branches. |
| [Curator](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/curator.py) | The [local curator](Curator.md) reports stale guides after 14 days and offers individual archive reviews after 30. A policy and move receipt track pins, pause and restoration. Only eligible, verified agent guides can be archived. | Change a supporting file while the review is open, interrupt a move and restore to a nonempty destination. Check `Tools/CuratorRecoveryTests.cs` and `Desktop/CuratorTests.cs`. |
| [Profile notes](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tools/memory_tool_store.py) | Prompt notes could remain stale after a reviewed memory change. Eligible native chats receive updated notes on the next request while preserving earlier messages. Large skill catalogs retain names before descriptions. | Change notes, compact and restore a backup. Imported, shared and previously unenrolled histories must stay isolated. Check `Application/ConversationPromptTests.cs` and `Tools/MemoryPromptGuardTests.cs`. |

### Live replies on this device

For two local clients on the same device, [live viewing](LiveReply.md) adds an optional one-turn preview alongside the committed conversation. The writer explicitly invites one viewer who already has access to that private chat. The recipient cannot approve tools, steer, interrupt or resume the active provider stream from the preview. It can miss very short replies. A disconnection leaves the writer running and the saved messages remain authoritative. See [transport checks](LiveTransport.md).

## Gateway restart recovery

Main’s [discard command](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_chat_turn_mixin.py#L755-L790) identifies one admission. Its [authority](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/session_authority.py#L1281) can resolve a whole lost execution, preserve a captured result and start waiting work. Both [Avalonia](Desktop.md#recover-a-lost-gateway-turn) and the [terminal](TerminalDiscard.md) review the affected group before one decision. Uncertain replies require receipt checks.

The [native owner](Server.md#lost-gateway-turns) additionally refuses stale group or queue membership. Its interrupt markers survive private branching and native backup. The original gateway can admit new work between the last check and the write. Older records with insufficient identity stay blocked. Detached HTTP jobs have their own recovery rules.

**Check** · Stop a gateway process during a turn with steering and a waiting image. Try an HTTP turn before recovery. Resolve the generation, interrupt the owner after the transcript commit and reopen it. The original inputs must not reappear in model context. The image should run once after explicit release.

## Selection, composition and saving

Main’s [session handler](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_commands_mixin.py#L649) can resume by title, ID or selection. The native [session selector](../src/Hermes.Application/SessionSelector.cs) checks the selected private chat again before opening it. A new entry above it cannot redirect a previously displayed number. Private titles are assigned inside the same transaction as creation or branching. A user title of `New chat` survives automatic naming. Connected clients use owner-issued session identities and keep the private list separate.

The [terminal editor](TerminalComposer.md) and [Avalonia editor](Desktop.md#compose-a-longer-prompt) handle multiline text without reinterpreting a pasted slash command. Draft conflicts and refused file previews leave the message unsent. An editor failure cannot authorize a seeded prompt.

Main’s [session exporter](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/session_export.py) distinguishes readable transcripts from restorable JSON. Native `/save` reviews one bounded snapshot of committed conversation text, checks it again at publication and refuses to replace an existing file. All three native `/save` formats are transcripts. The separate JSON backup includes more sensitive state. See [save a transcript](Desktop.md#save-a-transcript).

### Clipboard

The [main commands](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_commands_session_tools.py#L196-L242) copy the last usable reply or a numbered response and add a clipboard image to the next prompt. Both native clients now support these commands in attended private chats. [Response selection](ResponseSelection.md) uses committed history, including pages outside the current view, and skips failed turns by default. [Terminal image paste](TerminalClipboard.md) accepts PNG on the local desktop. Avalonia accepts a platform bitmap. Older imports may already contain metadata flattened into visible text.

**Check** · Put a tool call, a failed turn, a code fence and private reasoning in a chat. Copy by number and by default. Confirm the clipboard contains visible text only. Paste a PNG and inspect it before sending. Confirm the provider received no extra requests.

## Long conversations

Main’s [history window](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/apps/desktop/src/app/chat/history-window.test.tsx) and [stored reads](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/session_stored_reads.py) treat display history separately from active model context. The first port read all visible local rows including attachments when opening a chat. A connected resume could also fetch the entire transcript. For a compacted chat the owner’s physical row count can differ from the length of the visible conversation.

The local desktop opens up to 80 rows within a 3 MiB field budget. **Earlier** inserts older rows while preserving a partial reply, draft, recorded tool arguments and scroll position. Further navigation after four local pages uses a separate reading view. **Find in chat** searches every saved local conversation row eligible for display. It can open an older match without stopping incoming replies. The web and artifact panels read their own saved candidates. Retry, branch and full history export use stored originals. The [storage guide](Storage.md) describes the byte accounting, cursor rules and explicit expansion of oversized rows.

Connected clients negotiate `session-transcript-v1`. A compatible owner supplies a current page plus an independent older-page cursor. The native owner anchors the first page at the resume boundary, and the client installs the initial view before releasing live events to the desktop. Fallback to the previous full-resume path remains available on older gateways. A new viewer cannot recover a partial answer that the owner does not supply. Connected search and artifact panels cover loaded messages only.

**Check** · With a disposable original Python owner, a compacted conversation reported three physical messages and supplied 17 display rows across nine pages. A second fixture returned 538 distinct durable rows in two pages. Appends, reconnect and a concurrent streamed answer preserved the selected boundaries. The [desktop](Desktop.md#conversations-tabs-and-drafts) tests exercise read position, split panes, old search hits, an interrupted stream, preview restrictions and a canonical session ID that differs from the requested ID. See `Storage/TranscriptPageTests.cs`, `Storage/MessageSearchTests.cs`, `Desktop/TranscriptWindowTests.cs`, `Desktop/GatewayTranscriptTests.cs`, `Gateway/TranscriptTests.cs` and `SessionServer/TranscriptLiveTests.cs`.

## Revisiting an earlier prompt

Main’s [classic prompt picker](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_backtrack.py) numbers human prompts from the beginning. [Undo](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_session_mixin.py) counts from the end. The first port used the same command for file restoration. Both native clients now support `/undo [N]`, `/rewind`, `/rewind N` and `/rewind fork N`. File restoration uses `/rollback`.

**Private history** · The native clients keep the source chat and create a child immediately before the selected prompt. This differs from main’s in-place cut for ordinary undo. A selection carries the session, exact row, route and current history boundary. A competing writer can invalidate that choice. Branch creation copies eligible original rows, including earlier tool results. It drops later context and execution permissions. The [desktop](Desktop.md#return-to-an-earlier-prompt) stages saved attachments with the draft. The [terminal](TerminalRewind.md) retains the source’s attachments and asks before combining an edit with pending files.

**Shared history** · Main’s [lost-reply tests](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/apps/desktop/src/api/canonical-rewind-lost-reply.test.ts) exercise a different failure. If the owner already committed the rewind, selecting the newest prompt again would remove another turn. A connected desktop retains the request identity and target through a lost reply. After an acknowledged change, only the canonical refresh is repeated. The native owner limits this operation to idle registered API sessions, stores an audit copy of removed rows, and can reconcile its intent and receipt after an interruption. This never undoes external work.

**Check** · With two C# viewers and a disposable Python owner, a relay dropped a committed reply and a later refresh. Both operations recovered without a second cut. The observer received each new canonical view. Image prompts were refused. Separate native checks covered HTTP turns, pending followers, duplicate prompt text, file changes, active tool batches, compaction, competing edits, persisted idempotency receipts and interrupted writes. See `Storage/PromptHistoryTests.cs`, `Storage/ApiRewindTests.cs` and `RewindTests.cs` in Application, Desktop and Server.

## Processing speed and costs

The [main window logic](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/fast_mode.py#L57-L85) uses elapsed time to limit `auto` and `cold`. Both clients can now [review the exact model and endpoint](FastMode.md) for direct private messages on eligible routes. [Request and response tiers](FastAccounting.md) have separate accounting. A missing tier or charge is never inferred from ordinary model prices. Global defaults, managed Codex sessions, Bedrock and automatic retry of unsupported tiers remain outside this path.

**Check** · Let an approval cross the 60-second mark. Inspect the next outbound payload and usage row. Change the key during review or before dispatch and verify that no request reaches the provider. Confirm that a declined selection, a queued follow-up and a second chat retain their own ordinary settings.

## Local model inspection and launch

Main has a [GGUF reader](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/local_runtime/gguf.py) and a [runtime supervisor](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/local_runtime/supervisor.py). Both clients [compare all seven pinned builds offline](ModelCatalog.md), estimate memory for one CPU sequence and stage an existing GGUF after a digest review. Three split builds are shown for comparison only. A copy can be inspected later in a separate launch review. On Linux they can review and launch a selected server. Every launch starts a separate text chat, with its own ephemeral credential and no provider fallback. Network installation, GPU management and a model router remain open.

**Check** · Use the CPU binary listed in [main’s package lock](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/pm/lock.json) and synthetic GGUF weights. A keyless model request must fail, the authorized model ID must match, and a test reply must finish before the first private input is accepted. Kill the owner and server separately, replace the listener, swap the selected files while approval is pending and split a reflected credential between stream events. See `Hermes.LocalModels.Tests`, `Application/LocalModelTests.cs`, `Desktop/LocalModelTests.cs` and the [terminal guide](LocalTerminal.md).

## Goals, loops and interruptions

Main has a [standing goal manager](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/goals/manager.py), [recurring checks](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/loops.py) and [connected session actions](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/session_control_actions.py). The initial port offered a plan tool and scheduled routines, but neither captured the objective, success criteria and per-chat continuation budget.

Private [goals and loops](Goals.md) now save changes before starting. The owner asks for approval of the provider, task and remaining budget. A single lease covers the run, including waits. The client records each reserved step before dispatch. A different client can pause the owner. Lost ownership, a rejected operation, a changed destination or queued input can interrupt the run. There is no automatic replay on restart. The tool-free [evaluator](GoalJudge.md) checks model-cited text and requires explicit support for each condition. It cannot certify an external outcome.

The CLI and desktop use the same local state. A connected desktop can read and change existing controls supported by a compatible gateway, including legacy heartbeats. It compares current state with what was shown before sending an action. A goal continuation message requires a separate decision. Read and write are separate operations on the original gateway, so it remains possible for another client to act in between.

**Check** · Interrupt a process during an actual file edit and a separate evaluation with `scripts/CheckGoalRecovery.cs`. Reopen, inspect the previous effect and verify a new approval before any further calls. Simulate delayed ticks, repeated answers, expired budgets, competing clients and an uncertain stop condition. See `Application/GoalRunTests.cs`, `Application/LoopRunTests.cs`, `Desktop/GoalTests.cs`, `Desktop/LoopTests.cs` and `Gateway/SessionControlTests.cs`. An isolated original owner accepted all 14 implemented control actions. A separately approved continuation produced one generation and one evaluation with a local model fixture.

**Bounds** · Native automation requires a foreground owner and an explicit finite limit. Recurring checks have a 30-second minimum interval. The local scheduler does not execute gate commands or resume from a wait automatically. The native WebSocket server does not publish private automation controls.

### Pausing work across clients

[Main’s emergency stop](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/estop.py) prevents new work while allowing an active turn to finish. The initial port had per-job controls only. [Desktop](Desktop.md#pause-new-work) and [terminal](TerminalPause.md) now check the same local `ESTOP` files. A profile and its home can each hold work. A marker with an unreadable or damaged body still counts. A scope can be lifted only by its local operator, and clearing one leaves the other intact. This differs from main’s combined clear. The optional reason stays local.

Checks occur before claiming a schedule slot, starting a board task, charging a goal or loop, launching a local model and admitting a new turn. Work already admitted can finish, including its tool round or a bounded evaluation. A short pause that appears and disappears between checks can go unnoticed. A pause cannot terminate existing shell processes or revoke the permissions of another account with write access to the profile.

**Check** · Hold a reply open, pause from a second client, complete an approved tool call, retain queued text and attachments, then resume only the intended scope. Verify that previously accepted request IDs keep their receipts and that a fresh interrupt cannot stop the active turn. See `Application/AdmissionTests.cs`, `Desktop/DispatchControlTests.cs`, `SessionServer/DispatchPauseTests.cs`, [HTTP receipts](Server.md#pause-new-work), [messaging](Messaging.md) and [group release](../src/Hermes.Gateway/README.md#group-chats).

## Parallel work

Main exposes [per-child controls](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/apps/desktop/src/app/chat/composer/status-stack/subagent-controls.tsx), [gateway steering and interruption](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tests/gateway/fixtures/subagent_remote_control_peer.py) and [finite outcomes](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tests/tools/test_finite_delegation_outcomes.py). The original native implementation ran a batch and returned the aggregate. An operator could only cancel the parent.

The [desktop](Subagents.md) and [terminal](TerminalWorkers.md) now distinguish the running child from its saved outcome. The native owner can offer the same joined, read-only work in an explicitly enabled project. The tool preview pins the model and endpoint and lists the actual tools for each child. Successful findings have a bounded separate record. The original parent request and tool response still belong to ordinary chat history. Compare the [upstream redaction tests](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tests/tools/test_delegated_output_redaction.py).

**Check** · In a Linux desktop and a terminal, approve two children, steer the first and stop the second. Verify the parent gets one finding and one cancellation. In a separate C# viewer against the pinned Python owner, mount two already-running children after the parent goes idle. Read the log and transcript on demand, direct only the selected child and reject both old controls when a successor starts. The original owner can run background children. Native batches wait for all children and save no raw child transcript.

## Reviewing memory and skill edits

[Main’s approval settings](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/approval/write_approval.py) and [decision commands](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/write_approval_commands.py) can stage library changes. The first native version could only ask during a live turn. The [desktop](Desktop.md#review-memory-and-skill-proposals) and [terminal](TerminalWrites.md) now support a separate deferred mode for memory and for skills. It covers interactive tool calls, `/learn` and automatic review. Existing operator edits remain direct. Disabling deferred mode restores live approval.

**Difference.** Native clients record the complete before and after contents, including skill resources, and explicitly review each item even for `approve all`. A stale target stops the change. Two independent proposals against the same original file may conflict after one is applied. The native inbox is private to the profile and is outside the [backup](Backup.md). Connected chats do not receive private inbox access.

**Check** · Stage notes and a skill without applying them. Change the original files from another client, race approval and rejection, rotate a credential, and kill a publisher while it holds an active claim. Inspect [the surviving journal](WriteInboxStorage.md) without reapplying a change. See `Desktop/WriteInboxTests.cs`, `Application/WriteInboxIsolationTests.cs`, `Tools/MemoryPlanTests.cs` and `Tools/SkillProposalTests.cs`.

### Ownership across local processes

A Linux reproduction with the same profile and different `XDG_RUNTIME_DIR` values exposed a false interruption. A second client could not see the owner's named mutex. It reported live workers, side jobs and library edits as abandoned. The native session database now records physical identities for private lock files. A client must find the original file and prove that the owner released it. An absent, inaccessible or replaced marker keeps the operation held.

[Upgrading existing profiles](OperationRecovery.md) requires closing every older native client. Unknown pre-upgrade work stays held until the operator explicitly reviews it. The [Linux lifetime check](ClientLifetimes.md) verifies a live owner, cancellation with a slow provider, voluntary exit and forced termination across runtime directories. This test has not run on Windows or macOS.

## Automation templates and suggestions

[Main's blueprint catalog](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/cron/blueprint_catalog.py) supplies 16 definitions. The native [forms and renderer](BlueprintCatalog.md) preserve fields, recurrence choices, prompts and the original invalid competitor-watch default. A direct differential check covered 4,526 input and rendering cases, including 613 rejected cases. Private local scheduling defaults to the routine inbox. An external report requires a configured alias and review of its resolved address.

Seven templates are usable without extra services. Nine remain unavailable until the relevant mail, calendar, web or history requirements are met. The four [starter suggestions](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/cron/suggestion_catalog.py) have a separate review flow. The daily greeting can use its explicit fallback. The other three stay marked unavailable. [Suggestions from chat](RepeatTask.md) require a request from the operator, a reviewed excerpt and an eligible completed local file report. They do not run automatically during ordinary conversation.

**Check** · Approve a suggestion concurrently from two clients and verify that both receive the same routine ID. Terminate a client during acceptance and inspect the preserved proposal or the committed receipt. Change the model, credential, pause state, project files or recipient during a preview. An expired decision must leave the schedule unchanged.

## Messaging controls

[Main's gateway commands](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/slash_commands.py) distinguish silent startup, sender identification, muted ordinary messages and optional reply metadata. The [native adapters](MessagingControls.md) apply identity and room authorization first. A muted message gets a terminal receipt before audio, model or conversation work. An acknowledged mute or footer change cannot toggle twice when the event is delivered again.

Native preferences are per platform, bot, sender, chat and thread. One group member cannot silence other senders or change their footers. The native footer limits output to the public model selection and wall time. It omits paths, credentials, deployment identity and token counts.

Main’s [home selection](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/slash_commands.py#L974) also serves delivery workflows. The native [Telegram DM controls](MessagingTransfers.md) use a separate, revocable destination for [continuation notes](Transfers.md). A recipient’s pull retrieves the exact reviewed message. A second command can place it into a fresh isolated conversation. Native `/handoff` leaves the original owner, tools and history in place. `/topic` reports the private thread. It cannot change Telegram’s topic settings.

**Check** · Use the same sender under another bot or in a neighboring topic, revoke a pin, deliver a command predating approval and restart after writing the recipient conversation. Each retry needs an explicit command. A stored note can never authorize a provider call on its own.

## Independent tasks and reviews

Main’s [background prompt](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tui_gateway/methods_prompt.py#L1392) starts an agent with its own conversation. Its [review command](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_commands_mixin.py#L1481) hands a conversation snapshot and optional focus to a reviewer. Main can integrate a completion into the parent session.

**Implemented with limits.** [Desktop](Desktop.md#independent-tasks-and-reviews) and [terminal](TerminalBackground.md) let the foreground reply and queue proceed. `/bg` starts from the task alone. `/review` includes bounded recent saved evidence. Each private job requires approval, has a fixed provider and workspace, and can at most read and search files. Findings and costs have their own receipts. A killed owner cannot replay a job. Another local client with the same profile can stop the exact private job. Its running provider retains its slot until it exits.

**Connected sessions.** The original Python owner can broadcast even a silent completion to other viewers. A connected client reviews that risk before starting a task. A native owner requires an explicit server flag and returns results only to the requesting subscription. Neither client retries an unconfirmed start. See `Desktop/BackgroundWorkTests.cs` and [gateway behavior](../src/Hermes.Gateway/README.md).

## Mixture of Agents

The [upstream loop](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/moa_loop.py) can use several advisors and an aggregator. Both native clients support [one reviewed question](Mixture.md) with two or three advisors. Each route uses its own selected protocol, model and optional key variable. The second review displays all advisor replies and the exact message that would transfer them. Only a complete combined answer and its original question enter history, together. Retry returns to review. Receipts cover unsuccessful and cancelled requests too.

The native version keeps one local preset per profile. It runs without a chat transcript, tool definitions, an automatic fallback or hidden retries. Persistent virtual-provider selection, partial advisor sets, cross-turn alternation and cached answers remain outside this path. [Usage accounting](MixtureReceipts.md) records unknowns separately and withholds destinations on transfer.

## Side questions

Main can answer a [side question](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/side_question.py) during a turn. Its [gateway protocol](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/session_tui_side.py) identifies completions by task ID. The initial port lacked an independent request path. Passing the question through the ordinary composer risked turning it into steering or a new turn.

The [native panel](Desktop.md#ask-a-side-question) and [terminal command](TerminalSideQuestions.md) use a single text-only request and a bounded snapshot of committed conversation text. The snapshot omits oversized messages, attachments, raw tool data and private instructions. It leaves the main context and approval state untouched. Native execution has no tools, retries or fallback. Main may use a cache-preserving fork, attachments or an auxiliary model.

**Check** · While the parent is streaming, send a side question. Verify that only the side request has no tools, the queue keeps its original order, and the reply appears outside the parent transcript. Cancel the question and separately interrupt the parent. Neither cancellation should stop the other operation. Test an early response, two viewers, parent generation changes and a lost acknowledgement. The pinned Python gateway shares side events with viewers. The native server restricts delivery to the requesting subscription and keeps the answer out of replay.

## Queue order and turn control

The [main command registry](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L133-L158) treats `/q` as queue and `/s` as steer. The first terminal port accepted `/q` as quit. It could also apply a new message to a different turn after a queue changed. Both clients now reserve these commands during a reply. A private edit keeps frozen attachments. Moving or replacing a message holds the queue for review. The store verifies the complete reviewed order before committing the next message and its initial title.

The [native owner](../src/Hermes.SessionServer/README.md#review-and-change-a-queue) checks the active turn, generation, hold state and ordered admission IDs. Main can replace a pending prompt at the tail. Controls that could interrupt a newly promoted turn are unavailable there. `/stop` targets the current reply. Review [independent jobs](Subagents.md) and terminal processes separately.

**Check** · Reorder two messages during a reply, edit an item from another client and attempt a stale clear. The queue must survive. Review the new order, resume it and verify that each message appears once. See [desktop](../tests/Hermes.Desktop.Tests/QueueCommandTests.cs), [host](../tests/Hermes.Application.Tests/QueueAdmissionTests.cs) and [terminal](TerminalQueue.md) coverage.

### Typing before an answer finishes

[Main routes busy input](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_tui_mixin.py#L1415-L1463) according to its selected policy. The two native clients keep the existing controls until the operator chooses [`/busy queue`, `steer` or `interrupt`](BusyInput.md). The choice applies to a single freshly typed line and its original turn. An interrupt keeps a draft for a separate decision. It does not start a replacement request.

**Check** · Let the answer finish between the first key and Enter. Let a second queued turn start. Paste a slash command and open a tool question midway through another line. In every case the later turn or question must remain unaffected. Exercise all three modes with a reader, a reasoning choice or a reviewed speed tier. The saved line must never inherit these grants.

## Project plans and changes

Main [writes a project plan](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/plan_prompt.py) and [compares local changes](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/working_diff.py). The first port displayed the task list for `/plan` and used `/diff` for one checkpoint. Move those workflows to `/activity` and `/checkpoint-diff` in the terminal.

[Project plans](Desktop.md#plan-project-work) use a separate read-only reader and at most eight tool rounds. The native clients keep the proposal out of chat history and require approval for a new file under `.hermes/plans/`. Read-only mode previews the result. [Local diffs](GitChanges.md) compare raw files against the index or HEAD without invoking repository helpers, filters or a shell. A separate session view reads retained checkpoints. Local-only scope, unsupported Git layouts and omitted paths are documented in the guide.

**Check** · Attempt a model-requested write during planning. Decline a plan, swap the selected folder while reviewing another and approve one unchanged proposal. Only the final approved document should exist. Compare staged and unstaged edits to the same file, plus an untracked file. See [application planning tests](../tests/Hermes.Application.Tests/ProjectPlanTests.cs), [desktop workspace tests](../tests/Hermes.Desktop.Tests/ProjectChangesTests.cs) and [Git fixtures](../tests/Hermes.Tools.Tests/GitChangesTests.cs).

### Linked worktrees

In a [linked worktree](GitChanges.md#linked-worktrees), the index and HEAD belong to the selected checkout. Shared objects and refs belong to the common repository. The native reader verifies the reciprocal route and requests access to that specific metadata for each preview. A substituted pointer, including a replacement with identical bytes during approval, invalidates the operation. Creating and pruning worktrees remains separate from reading changes.

![Review the selected checkout and the shared metadata paths](images/worktree-approval.png)

Main’s [worktree command](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_commands_mixin.py#L819-L883) switches a session into a new tree and can reclaim old trees. Native [desktop](Desktop.md#inspect-and-create-git-worktrees) and [terminal](TerminalWorktrees.md) commands list registrations, audit one checkout and create a reviewed detached checkout. The current chat stays in place. Cleanup is limited to a registry preview. A Git lock protects the new registration from ordinary pruning, and the checkout remains writable.

**Check** · Edit a tracked file locally and approve a second checkout. Verify the detached HEAD with Git and compare the copy to the committed file. The original edit must survive. Deny a sibling audit and change permissions after a creation review. Neither operation should proceed.

### Project instructions

Main [queues an inspection prompt](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_commands_mixin.py#L1169) in the current project. The native [`/init` workflow](TerminalInit.md) asks before sending the current instructions to a provider. It permits a separate, read-only scan. The operator then sees the exact diff and final file before allowing a save. Only a marked section is generated. A changed file or folder invalidates the approval. Unrelated text and the existing file encoding survive a merge.

## Additional checks

| Upstream behavior | Finding and change | Regression evidence |
| --- | --- | --- |
| [Workspace references](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/context_references.py) | The initial composer sent references literally. Private desktop and terminal input now offers a [frozen preview](WorkspaceReferences.md) for files, line ranges and directories. Approval covers a single message and route. Queue edits require review. Retries reuse approved bytes. Steering, automatic prompts and remote messages cannot initiate local file expansion. | `Application/ReviewedWorkspaceInputTests.cs`, `Desktop/WorkspaceInputTests.cs` and `Cli/TerminalReferenceTests.cs`. A real terminal sent the same approved excerpt after modification and deletion. |
| [Busy API runs](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/platforms/api_server_run_busy.py) | [Detached runs](Server.md#submit-to-a-busy-chat) now support queued input, steering and interruption. A held request survives a crash without automatically replaying a possibly delivered message. | `Server/RunQueueTests.cs`, `Server/RunQueueStorageTests.cs`, `Server/RunSteeringTests.cs` and `Routines/SchedulerRecoveryTests.cs`. |
| [MCP resources and prompts](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tools/mcp/handlers.py) | Tools-only discovery excluded other server capabilities. [Enabled servers](MCP.md#browse-resources-and-prompts) can list and read resources or retrieve prompts. The identifier must come from the same live server’s approved listing. Returned roles and embedded instructions remain tool data. | `Mcp/UtilityTests.cs` covers capability-only servers, denied reads, stale listings, malicious content and cancellation. The SDK processes responses before the output cap is applied. |
| [SQLite previews](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tools/builtin/files/extract.py) | A regular, closed database can supply a [bounded schema and row-count preview](../src/Hermes.Tools/README.md#sqlite-previews) via an isolated snapshot. Live or WAL-mode databases and sidecars are excluded. | `Tools/SqlitePreviewTests.cs` checks that the original file and any live connection remain usable. |
| [Provider cooldowns](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/retry_utils.py) | Some explicit or fractional cooldowns previously fell back to a one-second retry. The native [runtime](../src/Hermes.Runtime/README.md) now preserves bounded wait guidance and suppresses unsafe replay after ambiguous or started responses. | `Runtime/ProviderCooldownTests.cs`, `Runtime/CooldownBoundaries.cs` and `Runtime/VendorCooldownTests.cs`. |

## Finding commands and inspecting settings

The [main registry](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L312-L342) includes a palette, redraw, version and diagnostic commands. The native [terminal picker](TerminalPalette.md) limits results to the current connection and stages a selection for a second Enter. Avalonia uses its existing command center with an optional search phrase. Both clients have [version and diagnostic reports](Diagnostics.md) that leave out paths, names, credentials and chat content. Here `/debug` has no upload action.

**Check** · Filter on a narrow terminal, resize, cancel with a draft and exercise the shortcut during active queue handling. In a connected chat check that diagnostics omit private profile settings. In Avalonia, keep an attachment and an unsent message across the report.

The [timestamp and status commands](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L196-L202) work with their aliases. [Terminal display](TerminalDisplay.md) describes the static busy mark, platform limits on battery readings and the distinction between live and saved times. Desktop preserves access to running services while hiding counters. Connected choices do not edit the remote profile.

### Private model, tool and display settings

| Pinned behavior | Native choice | Verification |
| --- | --- | --- |
| [Session model](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L190-L193) and [reasoning](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L222-L226) | [Select a model](ModelOptions.md) on the current provider and review reasoning effort for direct messages. No global, hidden-reasoning or one-turn controls. | Change the provider or session during review. Retry with a held prompt and a pending queue. Check that the input stays available and that only approved direct generation receives the requested effort. |
| [Tool groups and MCP](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L245-L252) and [reload](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L302-L303) | [Review group changes](ToolControls.md) for future turns. Inspect local configurations without reloading the environment or starting processes. | Change settings from another window before accepting. A stale selection must fail. Keep an existing executor alive and verify the next turn uses the new groups. |
| [Tool progress](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L206-L209) | [Cycle four levels](ToolProgress.md) and toggle focus separately from logging. | In a split window, hide tool lines on one side while the other side is running. Decline a change. Check the decision, stored receipt and usage. |
| [Session details](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L175-L179) and [usage](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L319-L322) | [Current chat reports](SessionReports.md) separate recorded totals, estimated context and partial cost. No live rate limit checks or resets. | Compare two chats, change the model and compact the transcript. Only the active context shrinks. Keep missing usage and unknown prices visible. |

## Where profile commands run

| Main behavior | Native behavior | Check |
| --- | --- | --- |
| [Reconnect queue](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/gateway/run_shutdown.py) | [`/platforms`](Platforms.md) reaches one messaging owner on this device. The host can keep healthy adapters active after another fails. Only an attended local operator can change retries. | Start a second process. Pause a failing adapter while another runs. Restart the owner before approving a change and check that the old approval cannot apply. |
| [Installed plugins](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L307-L309) | [`/plugins`](PluginInventory.md) reads user manifests and Python status without importing code. No updates, installation or activation. | Give an enabled plugin a side effect on import and a malformed neighbor. Verify the list, confirm the side effect never occurred and inspect an external home without creating a native profile. |
| [Account billing](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/nous_billing.py) | [`/billing`](Billing.md) and `/billing plan` use the current Portal sign-in to fetch balance or plan details. No extra scopes, changes or payment links. | Simulate missing values, role restrictions, cancellation, redirects, expired tokens and a sign-out during the request. Confirm one read and no model request. |
| [Terminal skin and local image commands](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L229-L230) | [Nine built-in palettes](TerminalSkins.md) preserve plain output when color is disabled. [`/image PATH`](ImageAttachments.md) decodes a static workspace image into the draft. | Change palettes across private profiles and a connected chat. Stage a quoted path and verify the preview, draft and transcript. Try an ignored, linked or animated file and a replayed command. |

## Keeping a page open

[Main’s browser command](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L304-L306) attaches to a live Chromium-family browser. The [native reader](ReaderTransport.md) implements connection, status and disconnection for static public HTTPS pages. It supports later navigation, scrolling, links, snapshots and back. Access to an existing browser, its cookies and dynamic pages remains a gap.

**Check** · In one private session, approve a page and a link on successive turns. Decline a later snapshot and look for the unapproved excerpt in the transcript and next model request. Abort a held review, change permissions before provider dispatch and check that another client cannot inherit the reader. Disconnect while a reply is streaming and preserve the next draft.

## Everyday workflows

- **First use.** Main’s [onboarding flow](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/apps/desktop/src/components/onboarding/flow.tsx) gives a provider-specific recovery path. The Avalonia setup now separates installed local servers, hosted presets and custom endpoints. Loading a model list uses the selected route. Changing destinations clears temporary credentials. Failed discovery permits manual entry. A message typed before setup remains a draft. See `Desktop/ModelSetupTests.cs`. The [web settings form](Web.md) also supports search, extraction, public-page navigation, domain rules, timeouts and cache limits without hand-writing JSON.
- **Editing.** Main tracks [read coverage](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tools/builtin/files/tracking.py), [candidate integrity](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tools/builtin/files/guards.py) and [multi-file patches](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tools/builtin/files/v4a.py). The native implementation combines out-of-order reads, checks replacement bytes and file versions, validates complete JSON and YAML candidates, and limits patch correction to unambiguous whole-line matches. See `Tools/ReadCoverageTests.cs`, `Tools/WriteGuardTests.cs` and `Tools/PatchLineMatchTests.cs`.
- **Finding files.** Main’s [search fixtures](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tests/tools/builtin/files/test_search.py) distinguish hidden directories, glob depth and directory matches. The native search now distinguishes `*` from `**`, handles anchored ignore rules and skips hidden descendants by default. Reads start with up to 2,000 lines and include bounded conflict and continuation hints. See `Tools/SearchScopeTests.cs` and `Tools/ReadFeedbackTests.cs`.

## Remaining differences by user impact

1. **Shared control.** Private local clients observe committed messages. One explicitly invited client can [preview a reply](LiveReply.md) on the same device. The writer retains all turn controls and permissions. A gateway shares live session state within its own access scope. Attaching to a gateway never publishes all local private chats.
2. **Provider and local runtime coverage.** A managed launch uses an existing Linux CPU engine and one local text model. Both clients support offline comparison and reviewed local import. Main’s [model eligibility and staged installation](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/apps/desktop/src/store/local-setup-offer.ts), provider-specific login catalog and cloud account management are broader. A model preset describes a compatible protocol. Real vendor conformance and billing require separate checks.
3. **Runtime integrations.** The managed tools cover selected workflows. Execution of Python plugins, full interactive browser control, machine-specific capture, cloud sandbox fleets, every messaging adapter and every proprietary model transport remain outside this build. Existing Python users can keep those integrations on their original gateway.
4. **Distribution.** The release includes native self-contained packages. Platform installer integration, automatic updates, signing and notarization remain separate work. The [verification record](Verification.md) distinguishes Linux execution from cross-platform packaging.

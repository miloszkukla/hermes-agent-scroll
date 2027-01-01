# Native session server

`Hermes.SessionServer` adds the canonical session WebSocket to the [local HTTP API](../../docs/Server.md). The server uses the configured model of its API profile. It runs in the same process as `AgentHost` and uses the same transcript store as the HTTP routes.

## Starting the owner

Set `API_SERVER_KEY` in the server and client environments, and configure a model on the API profile. The default profile for `serve` is `api`.

```sh
hermes-dotnet serve --port 8642
```

By default the API accepts chat turns without file tools. To authorize access to one workspace for the lifetime of the server, supply its directory when starting the owner.

```sh
hermes-dotnet serve --workspace /absolute/path/to/project
```

A workspace launch enables reads, searches, task planning, clarification requests and individually approved writes or patches on the WebSocket. A connected viewer with the API key can approve a write. Keep that key private. Each question expires after five minutes. The client cannot change the approved directory, add a model provider, enable unrestricted shell access or grant itself permanent approval. HTTP chat routes remain in chat-only mode.

The registry stores the original workspace and session IDs created through the API. A changed workspace or a private chat created outside the API does not become accessible through a profile name or a guessed session ID. On a workspace launch the WebSocket lists only sessions created for that same directory. Reusing the API root in another server process requires stopping the current owner first.

## Transport and recovery

1. Request `POST /api/gateway/attach` using the API bearer token. The result is a private grant. Keep it out of logs, URLs and persisted settings.
2. Upgrade `GET /api/ws` with the two WebSocket subprotocols returned by the grant. A ticket expires in 30 seconds and is consumed at most once. Browser origins, forwarding headers and non-loopback clients are rejected.
3. Read `gateway.ready` and `runtime.describe`. A new connection needs a new ticket. The [C# client](../Hermes.Gateway/README.md) performs these steps.
4. Create or resume a chat before submitting. Use stable IDs to identify create requests, submissions and edits across an explicit retry. The server records admission receipts before starting provider work. A lost connection does not cancel the owner’s turn.
5. On reconnect, use the saved replay epoch and sequence with `session.events.since`. An expired event window requires another `session.resume`. Large transcripts use `session.transcript` pages.

The API database keeps durable ownership, revision and admission records. After an unexpected restart a turn already executing can read `unknown`. Check the stored transcript before deciding whether to send a new prompt. Unstarted submissions reappear in a paused queue. The owner never resends an ambiguous turn automatically. Live events, approvals and unsubmitted image uploads have process lifetimes.

These recovery rules apply to WebSocket submissions. [Detached HTTP runs](../../docs/Server.md#submit-to-a-busy-chat) keep queued prompts in memory and persist their receipts. While an HTTP queue owns the session, WebSocket submissions return `session_busy`. The two interfaces share the chat and its execution generation. Each interface controls its own waiting inputs.

## Session selection and names

`dotnet-session-selection-v1` in `runtime.describe` identifies the native owner’s create-only option, selection tokens and mount checks. Every lookup is restricted to the active API registry, profile and authorized workspace. A scheduled delivery can appear as a picker row. It cannot be adopted by a named chat lookup. A private profile chat, unregistered row or moved workspace cannot be returned by these selectors.

| Request | Result |
| --- | --- |
| `session.list` with `scope: "stored"`, optional literal `query`, `limit` and `cursor` | A page of registered chats with `selection_token` per row and optional `next_cursor`. Live chats are included. |
| `session.list` with `title` alone | Zero or one row without attaching the viewer |
| `session.resume` with `session_id` and the selected row’s `selection_token` | Opens only that reviewed row. A stale selection returns `selection_changed`. |
| `session.resume` with `title` | Resolves the exact ID first, then the newest numbered continuation or the exact title. `Bot Chat` resolves only its exact name. |
| `session.resume` with `latest: "cli"` or `latest: "tui"` | Opens the most recently active matching conversation. CLI includes one-shot turns. Empty launch stubs are skipped. The owner never widens the authorized workspace. |

Use one selector at a time. Search cursors expire when the process, profile, query, scope or page size changes. The owner reads bounded metadata pages without loading drafts or transcripts. The selected row is checked again inside the registry lock. Native names use case-insensitive comparison after normalization. Duplicate eligible names can return `title_ambiguous`. Open an exact ID in that case.

```json
{"jsonrpc":"2.0","id":1,"method":"session.create","params":{"title":"Field notes","source":"cli","request_id":"CREATE_ID","create_only":true}}
```

`create_only: true` refuses a collision with `title_conflict`. Without it, a named create may return an existing chat. Inspect `named_created` before sending. A placeholder `New chat` is separate from the deliberately chosen name `New chat`. Archived names remain reserved. Explicit retries of a create request cannot silently adopt a later holder of its title.

```json
{"jsonrpc":"2.0","id":2,"method":"session.mutate","params":{"operation":"branch","session_id":"CHAT_ID","request_id":"BRANCH_ID","expected_revision":7,"expected_generation":3,"expected_subscription_id":"SUBSCRIPTION","payload":{"title":"Alternative","through_message_id":42}}}
```

The optional message ID is an inclusive visible boundary. Leave it out to copy the entire conversation. An empty chat or an incomplete tool exchange cannot be branched. The owner validates the name and inserts the child, its title and its copied history in one transcript transaction. The new rows have fresh IDs. The owner records the request before copying and returns the same `branched_session_id` on an exact retry. A crash between the transcript and receipt commits can return `outcome_unknown`. Inspect the list before choosing another action.

A rename uses `operation: "rename"` and `payload.title`. The current revision and, when supplied, subscription must match. A previous receipt can still be retrieved after a remount. A new edit using the old subscription is refused.

## Transcript pages

When `runtime.describe` advertises `session-transcript-v1`, read a stored chat with `session.transcript`. A preview does not attach a viewer or start a turn. Each read checks the requested profile, the API registry and the original workspace. The owner returns `session_id`, chronological `rows`, `next_cursor` and `reset`.

```json
{"jsonrpc":"2.0","id":1,"method":"session.transcript","params":{"session_id":"CHAT_ID","order":"latest","limit":80}}
```

| Order | How to continue |
| --- | --- |
| `latest` | Prepend each earlier page. A null `next_cursor` marks the beginning. New appends leave earlier pages in place. |
| `oldest` (default) | Append each later page. An empty page is caught up. Keep its nonempty cursor to poll for new rows. |

Pass `next_cursor` as `cursor` with the same session and order. The first unanchored page has `reset: true`. If a boundary disappears, the owner returns a fresh first page with `reset: true` again. Replace the old rows or resume the chat before continuing. A cursor for another session, profile or direction fails. The native store preserves original message IDs during compaction, so hidden model summaries leave these pages unchanged.

Each request reads up to `limit` stored messages (1–500, default 100). A page fits in 2 MiB of JSON. A single oversized row keeps its `row_id`, role and a text preview marked `truncated: true`. Treat a preview as incomplete. Native pages contain user, assistant and tool rows, including archived originals. Tool results can fall on a separate page from their calls. Image names appear as labels. Inline image requests are unsupported. [Read-only workers](#read-only-workers) have a separate, restricted view on this method.

### Open a live chat at its newest page

Use the [C# client](../Hermes.Gateway/README.md) methods `ResumeRecentAsync` and `ReadOlderAsync`, or follow these steps over the socket.

1. Send `session.resume` with `session_id` and `omit_messages: true`. The owner subscribes the viewer and returns an empty `messages` list, the stored `message_count`, current queue, open questions, plan and event position. It never releases held inputs or answers an approval on resume.
2. Use the native snapshot’s `transcript_cursor` as the first `latest` cursor. It includes the last saved row at resume time, even when a new message commits before the page arrives. An empty snapshot stays empty. A valid anchor returns `reset: false`. Resume again if the anchor went stale.
3. During a live turn, render `partial_assistant` separately from stored messages. An empty string clears an earlier partial. Apply subsequent events beyond the snapshot’s `last_sequence` in the same `replay_epoch`. Never use a transcript cursor to replay events.

Clients can continue using ordinary `session.resume` for inline messages. If a large snapshot returns `messages_omitted: true`, the existing full-history reader can still fetch `message_count` rows in oldest order.

## Rewind a shared chat

When `runtime.describe` advertises `dotnet-session-rewind-v1`, resume the chat and select a saved user message by its positive `row_id`. Ask the user to confirm the cut. Submit the snapshot’s revision and execution generation together with a fresh request ID.

```json
{"jsonrpc":"2.0","id":2,"method":"session.mutate","params":{"session_id":"CHAT_ID","request_id":"EDIT_ID","operation":"rewind","expected_revision":2,"expected_generation":7,"payload":{"target_message_id":39}}}
```

The owner removes the selected prompt and everything after it from this chat. The reply returns the original text in `target_message.content`, the number of removed rows in `rewound_count`, the surviving `new_head_id` or null, and both updated counters. Existing branches keep their own copies. A rewind does not resend a prompt, roll back files, undo provider charges or revoke earlier HTTP results. To keep the current conversation intact, create a branch instead.

Only active, complete plain text prompts are eligible. Skip rows with `attachment_count` above zero or `truncated: true`. Inline snapshots mark user rows that would cross a saved summary with `compacted: true`. The owner also rejects automatic turns, compacted targets, incomplete tool exchanges and archived chats. Earlier compaction summaries stay in context. A running turn, open approval, paused queue, HTTP reservation, uncertain admission or outstanding transcript lease blocks a new cut.

Every attached viewer receives `session.updated` with `operation: "rewind"` and a new replay epoch. Resume to replace the old transcript and plan. If the reply was lost, reconnect, mount the same chat and repeat the original request with unchanged parameters. Exact retries read the stored receipt even if another turn has since run. A different edit requires a new request ID. Old submission IDs still identify the original admissions.

The profile keeps the removed rows in a private audit until the API chat is deleted. They stay out of transcript reads, search, broadcasts and portable backups. After an interrupted write the owner uses that audit to reconcile the registry before serving the chat again. It never performs an unconfirmed cut on startup.

## Job inbox

When `runtime.describe` advertises `dotnet-session-inbox-v1`, the owner exposes results from the [HTTP job store](../../docs/Server.md#scheduled-jobs). Workspace launches keep this capability disabled. The API never reads the operator's personal routine inbox.

| Request | Result |
| --- | --- |
| `inbox.list` | Returns `items` and `unread_count`. Supply an optional integer `limit` from 1 to 200, default 50. The count covers the recent 200-result window even when the page is smaller. |
| `inbox.read` | Supply `session_id` and optional boolean `read`, default true. Returns `session_id` and the resulting `unread` flag. The change persists across clients and restarts. |

Each item carries `session_id`, `job_id`, `job_name`, `delivered_at` in Unix seconds, a `preview`, `unread` and `running`. The native owner lists finished attempts only. It checks the original job run, API registry membership and workspace before offering the link. Deleted, unlinked or mismatched chats stay out of the inbox. Resume the session to inspect it. Listing, resuming and marking a result never run the job again.

## Task plans

Workspace sessions can use `todo_list` when the chosen toolset allows it. `session.resume` returns the latest saved `todo_state` even with `omit_messages: true`. A missing plan is null. A plan contains `todos` and a numeric `revision`. Each item carries `id`, `content`, `status` and an optional `parent`. Apply each `todo.updated` event as a full snapshot, ignoring older revisions. An empty list at a positive revision clears the plan.

## Private side questions

When `runtime.describe` advertises `dotnet-session-btw-v1`, a connected viewer can ask one quick question about an open chat. Use `GatewayClient.AskSideQuestionAsync` after creating or resuming the chat. Check `PrivateSideReplies` before sending sensitive text to another owner. The original Python owner can broadcast side answers to the parent chat’s subscribers.

```json
{"jsonrpc":"2.0","id":3,"method":"prompt.btw","params":{"session_id":"CHAT_ID","text":"Which option did we choose?"}}
```

The owner takes a limited snapshot of committed user and assistant text. It sends the question and that snapshot to the configured parent provider without tools. Partial replies, draft text, queued prompts, attachment contents and tool results stay out of the snapshot. **The additional provider request can incur charges.** Reported usage counts toward the parent. The transcript, execution generation, plan, approvals and queue remain unchanged.

The RPC returns a `task_id` starting with `btw_`. Watch for one `btw.complete` event with the same `task_id` and the original `question` in its payload. The payload’s `text` is the answer or a generic failure prefixed with `error:`. A fast answer can arrive before the RPC reply. Match the session, replay epoch, authority epoch and subscription ID. A new parent turn can start or finish while the question is open.

**Only the original WebSocket subscription receives the answer.** It has no parent sequence or admission ID. The owner never publishes it to other viewers or saves it in chat history, queued inputs or replay. Disconnecting, detaching, mounting the same chat again, rewinding, archiving, deleting or stopping the owner cancels outstanding delivery. A provider may already have processed the call. Reconnecting neither retrieves nor resends it.

Send plain text up to 4,000 UTF-16 code units and 8,192 UTF-8 bytes. File references, staged uploads and client-selected model routes are unsupported. Only active interactive API sessions qualify. Private profiles and scheduled job sessions stay outside this method. A pause prevents new requests. A busy owner returns `side_question_busy`. The limit is one question per chat and four per host, with a 180-second answer deadline. A provider that ignores cancellation keeps its slot until the call exits.

## Background tasks and reviews

The operator can enable read-only tasks for a specific local project. Both commands are disabled by default.

```sh
hermes-dotnet serve --workspace /absolute/path/to/project --allow-background
```

**Anyone with the API key can request work on that project.** Choose a directory whose contents may go to the API profile’s configured model provider. A task can incur extra charges. The server requires the Files toolset and rejects SSH, Docker, the entire home, filesystem roots, linked paths and the profiles store. It keeps an open handle to the approved directory. Replacing the project at the same path requires a new launch. Files in the live directory can change between reads.

The owner permits only `read_file` and `search_files`. It grants no writes, command execution, web tools, memory, delegation or route changes. Enabling delegation separately leaves these restrictions in place. HTTP turns, scheduled jobs and groups cannot use this feature. When embedding, set `allowBackground: true` together with `approvedWorkspace` on `HermesApi.RunAsync` or `SessionServerEndpoints.MapSessionServer`.

| Command | Input sent to the configured model |
| --- | --- |
| `/bg TASK` | A new task with the supplied instructions, independent of the conversation history. |
| `/review [FOCUS]` | Up to ten recent committed user and assistant texts in this chat, plus optional focus. Long text may be shortened or omitted. Requires saved conversation text. |

Both use fresh, private working context. Neither includes queued drafts, partial replies, staged attachments or previous tool output. The foreground can continue, including through an outstanding approval. A background task cannot answer that approval, change a hold, cancel a turn or add messages to the chat.

Use the [C# client](../Hermes.Gateway/README.md) to prepare a request with `PrepareBackground`. Review the destination, workspace and sharing policy before calling `RunBackgroundAsync`. Only the native opt-in owner advertises `dotnet-session-background-v1` and `dotnet-session-review-v1`. The original Python owner can broadcast background results, use additional tools and retain a separate conversation. Check `PrivateBackgroundReplies` before sending sensitive work.

For direct WebSocket calls, create or resume the chat first. Send `prompt.background` with its `session_id` and current `subscription_id`. The default mode is `background`. A review with no focus uses empty text.

```json
{"jsonrpc":"2.0","id":5,"method":"prompt.background","params":{"session_id":"CHAT_ID","subscription_id":"MOUNT_ID","mode":"review","text":""}}
```

The acknowledgement returns `task_id` and `mode`. Match one private `background.complete` event by session, subscription, replay epoch, authority epoch and the payload’s task ID and mode. Its `text` is the answer or a generic failure prefixed with `error:`. A fast result can arrive before the acknowledgement. The owner sends no parent event sequence, partial output, tool trace or approval request. The API retains task status and usage accounting. Prompt and result text stay out of task storage, transcript and replay.

To cancel, call `CancelBackgroundAsync` or send `prompt.cancel_background` with the original session, subscription and task IDs. A successful response contains the same task ID and `cancelled: true`. No answer follows that cancellation. Cancelling a local wait alone does not confirm a remote stop. Disconnecting, remounting, detaching, rewinding, archiving, deleting or stopping the server revokes delivery and signals cancellation. A provider may already have processed the call. Never automatically resubmit after an uncertain connection failure.

The owner accepts one background task or review per API chat and up to four across the host. The five-minute deadline covers up to six model requests and sixteen file operations. Smaller profile limits still apply. A provider ignoring cancellation keeps its slot until it exits. Input is plain text up to 4,000 UTF-16 code units and 8,192 UTF-8 bytes, without attachment or file expansion directives. The answer limit is 16,384 UTF-16 code units and 32,768 UTF-8 bytes. A new task can return `background_busy`, `background_unavailable` or `dispatch_paused`. A local pause still allows cancellation.

## Read-only workers

The operator can enable `delegate_task` for one workspace at launch.

```sh
hermes-dotnet serve --workspace /absolute/path/to/project --allow-delegation
```

Choose a project directory without linked path components. The owner rejects filesystem roots, directories that contain the entire user home, and paths inside or containing the profiles store. The profile must enable the Files and Delegation toolsets and permit at least one subagent. When embedding, pass `allowDelegation: true` together with `approvedWorkspace`. HTTP turns and group chats stay outside this feature.

**Approving a batch allows additional calls to the parent’s model and provider.** Review the tasks, context, workspace, tools and round limit on the approval prompt. An attached viewer can approve once or deny. Each child can use a subset of file reading, file search and its own temporary task plan. A child receives its assigned task and context. It has no access to the profile’s separate subagent route, memories, skills, private conversation history, shell, writes or further delegation. The parent waits for the batch.

Look for `dotnet-session-subagents-v1` in `runtime.describe`. Create or resume the parent chat on this connection before using any of these methods. Always send the parent’s `session_id`. To select one worker, also send its `subagent_id`.

| Request | Result |
| --- | --- |
| `subagent.list` | Read live workers, the parent execution generation and recent outcomes. A `delegation_id` identifies one batch. Its `task_index` starts at zero. Joined workers produce no background retry entries. |
| `subagent.tail` | Read up to 16 KiB of fixed activity descriptions while the selected worker is live. |
| `session.transcript` | With a `subagent_id`, read the selected worker’s saved finding. Use `order: "oldest"` and poll using the returned cursor. The initial page resets the view. A successful worker can publish one redacted assistant row of up to 8,000 Unicode characters. |
| `subagent.steer` | Offer plain `text` of up to 4,000 UTF-16 code units and 8,192 UTF-8 bytes. A `queued` reply confirms admission. A child can finish before reading it. |
| `subagent.interrupt` | Ask one live worker to stop. Its siblings can finish. Refresh the roster to confirm the final outcome. |

Use the latest live row and its `execution_generation` for controls. Refresh after a reconnect or a `subagent.start`, `subagent.progress` or `subagent.complete` event. A `child_session_id` labels a restricted view. It cannot be resumed as a chat. The worker view excludes prompts, tool buffers, partial model text and reasoning. The parent chat still contains its own tool calls and results.

Give each native steering action a fresh `request_id`. An explicit retry with the same ID, worker, generation and text returns the stored admission status. The registry stores a digest and status. Reusing an ID with different content fails. If the owner lost power before recording the outcome, `outcome_unknown` leaves the decision to the operator. Never replay a steering request automatically. An operator pause blocks new batches and steering while preserving reads, exact receipts and interrupts.

Reopening the same workspace with delegation enabled restores access to the most recent 50 finished worker records. A restart never reissues work. A branch has its own record set. Deleting the parent or rewinding past the owning prompt revokes the associated worker records.

## Context usage

`session.context_breakdown` accepts a `session_id` and an optional matching `profile`. The session must belong to this server’s API registry and the approved workspace. Reading the report does not subscribe the caller, start a model request or change the chat.

The owner estimates the current prompt, allowed tools and active history. Compaction replaces earlier messages with the saved summary in this estimate. A queued prompt and a partial response are excluded until committed. Chat-only sessions count no tools. The report excludes prompt content, model names, file paths and credentials.

The main-branch response contains `categories`, `estimated_total`, `context_max`, `context_used`, `context_percent`, `context_estimated`, `context_source` and an empty `model` string. The meter stops at 100 percent while the estimate retains any excess.

The server advertises `dotnet-session-context-budget-v1` in `runtime.describe`. Clients can request `context_budget: true` in `client.capabilities` to receive an additional `budget` object. It reports the output reserve, input limit, remaining headroom, automatic compaction threshold, tool and message counts, and whether the system prompt is provisional. The [C# client](../Hermes.Gateway/README.md#inspecting-a-chats-context) negotiates this on each new connection.

## Steering and queued prompts

Use `session.steer` to send plain text to the current execution generation. A `queued` response reserves space in the running turn. The agent saves corrections between model requests, after any outstanding batch of tool results. If a response has already arrived, the agent can start a further model request within this turn. This can incur extra provider charges. During final wrap-up the inbox closes. A rejection with `delivered: false` confirms that no correction entered the turn. Keep a draft until its submission ID appears on a saved user message.

Use `prompt.submit` for a separate, ordered turn. Each session holds up to twelve queued turns. `session.info` events and `session.resume` snapshots include `pending` and `queue_held`. Follow each pending row’s advertised `controls`.

**The profile’s private `api-sessions.db` saves each waiting prompt and its images in the same transaction as its receipt.** Reopening a saved queue requires explicit release, prioritization or cancellation. An ordinary new submission returns `queue_held` until that decision is made. Retrying a previous submission with identical content and the original ID returns its receipt. The server clears its saved payload after a transcript commit, cancellation, replacement, terminal result or chat deletion. A transfer with uncertain delivery is excluded from recovery. Across all sessions the owner limits outstanding input to 64 MiB of encoded payload and 3,072 waiting rows, including holds in unopened chats. A session’s encoded pending text is limited to 1,600,000 bytes so a reconnect snapshot fits on the wire.

| Request | Effect |
| --- | --- |
| `prompt.submit` | Append a turn. An optional `interrupt_admission_id` stops that admission only if it is still running after the new input is accepted. Failed requests and duplicate retries never interrupt a successor. |
| `prompt.steer_queued` | Offer plain text at the next model request boundary. The row reads `started` with `steering` set until the turn settles. If the agent reaches a final answer before reading the text, the row returns to its original queue position. |
| `prompt.replace_queued` | Retire the old admission and append a replacement in one transaction. Retry only with the same original admission, new submission ID and content. An edit leaves a held queue paused. |
| `prompt.send_queued_next` | Prioritize a waiting turn, including its attachments. Release a hold and interrupt the current turn. Repeating this request for a started turn leaves it running. |
| `prompt.cancel` | Cancel a queued turn or withdraw a transfer before the agent begins saving it. A committed transfer stays in the transcript. |
| `session.interrupt` | Stop the requested execution generation. Supply `hold_queue: true` to pause queued turns. |
| `prompt.resume_queue` | Release a hold. A new submission also releases a manual hold in the current live session. |

Failed admissions roll back completely, including edits to queued entries. Upload image bytes again when retrying because staging handles are single use. A `dispatch_paused` refusal also permits reuse of the original handles on the same connection until the files are staged again.

Use `prompt.receipt` to confirm delivery. A transfer that received a response and finished successfully settles as `steered`. An interrupted transfer that reached the transcript will never run again as a separate turn. Its `steer_evidence` reports `consumed` if an assistant response followed it, `needs_confirmation` if that response never arrived, or `unknown` when the result could not be established. Check tool effects independently. A graceful shutdown parks all remaining queued turns after its workers finish.

### Review and change a queue

When `runtime.describe` advertises `dotnet-session-queue-v1`, call `prompt.queue_snapshot` with a mounted `session_id`. The owner returns the session, profile, source, execution generation, running and held flags, active admission ID and pending rows. This read leaves the existing subscription, open approvals and private side questions intact. Waiting rows carry the full text and `attachment_count`. A row with `status: "started"` belongs to the current turn or a steering transfer.

Collect the `admission_id` values of the `queued` rows in order. Send that exact list, the reviewed generation, active admission ID when present and hold flag with one action. For example, to move the last of two waiting prompts to the front, use the following request.

```json
{"jsonrpc":"2.0","id":4,"method":"prompt.update_queue","params":{"session_id":"CHAT_ID","request_id":"EDIT_ID","action":"move","expected_admission_ids":["A","B"],"execution_generation":7,"active_admission_id":"CURRENT","expected_queue_held":false,"admission_id":"B","position":0}}
```

| Action | Required fields and effect |
| --- | --- |
| `edit` | Give the target `admission_id`, a fresh `submission_id` and nonblank `text` up to 262,144 UTF-16 code units. The new admission keeps the original position and all images. |
| `move` | Give the target `admission_id` and its final zero-based `position` among waiting rows. Steering transfers keep their reserved places. |
| `remove` | Give the target `admission_id`. Cancel only that waiting entry. |
| `clear` | Cancel the reviewed waiting entries. The running turn and in-flight steering transfers continue. |

Interactive GUI, CLI and TUI sessions offer all four actions. API and one-shot sessions allow removal and clearing. Editing or moving a held queue preserves the hold. A local operator pause still permits removal and clearing. Every change commits the new order, held payloads, settlements and retry result together.

The reply includes the resulting `admission_ids`, cancelled IDs in `removed`, the resulting `queue_held` flag and an edit’s new `receipt`. If a reply was lost, mount the same chat and repeat the original request unchanged, including `request_id`. This returns the original result even after restart. Read the queue again for its current state. Reusing the ID for another change returns `request_conflict`.

Use the same review fields on `prompt.steer_queued`, `prompt.send_queued_next`, `prompt.replace_queued` and `prompt.resume_queue`. With these fields and `queued: true`, `prompt.submit` appends only behind an active turn or to an already held queue and never releases the hold. Use `queued_only: true` on `prompt.cancel` to refuse cancellation once the entry starts. To withdraw a steering transfer, send the `execution_generation` from its started receipt. This prevents a late withdrawal from stopping a later turn under the same admission ID.

Pass the reviewed `execution_generation`, `active_admission_id` and `expected_queue_held` on `session.interrupt` and `session.steer`. After `generation_conflict`, `queue_changed` or `admission_started`, refresh and let the user review the new state before acting. The [C# client](../Hermes.Gateway/README.md) provides these checks through `ReadQueueAsync` and the overloads that take a single-use queue snapshot.

## Operator pause

The owner checks its profile and root pause before admitting or starting work. Only the local operator can lift that pause. New submissions, queued edits, steering and queue releases return `dispatch_paused` without the operator’s private reason. Current turns can finish. Approvals, clarification replies, interrupts, cancellations, history, receipts and exact retries of accepted submissions remain available.

When the owner observes a pause, it holds waiting inputs in their original order. A turn ending during the pause publishes that hold in `session.info` before `turn.finishing` and `message.complete`, including when the provider fails. After the operator resumes, reconnect or call `session.resume` to review `pending`. Use `prompt.resume_queue` to release the queue, `prompt.send_queued_next` to choose the next entry or `prompt.cancel` to discard one. Reconnecting and lifting the pause never start these held inputs automatically. Existing manual holds retain their usual controls.

## Optional local groups

**Shared room text goes to each selected member’s configured provider and can incur separate charges.** Group chats are disabled until an operator explicitly selects two to six existing profiles under the same root.

```sh
hermes-dotnet serve --group-profiles alpha,beta
```

The operator must configure each member’s saved provider and model first. The server reads provider settings at launch and stores room history in the API owner’s private registry. Changing the allowed profiles, provider endpoints or models selects a separate room collection. Each member receives recent public room text. Personal histories, profile instructions, memory, skills, credentials belonging to other members and workspace tools stay outside the discussion.

The host processes requests in order. Each request gets one pass through the room roster. Use a member’s `@handle` to choose who answers this request. A message without a recognized handle, or with `@all` or `@everyone`, invites everyone. **Mentions choose responders only.** Future room turns can include earlier text as context for any member.

The native implementation exposes `groups.capabilities`, `groups.list`, `groups.create`, `groups.state`, `groups.log`, `groups.send`, `groups.resume`, `groups.stop` and `groups.disband`. Stop cancels queued and active room work. A provider may already have processed a request. Disband permanently retires the room ID while retaining its private history. On restart the owner marks interrupted room submissions cancelled and makes no automatic provider calls. Peer gateways, file sharing and automatic multi-round deliberation are outside this local mode.

An admitted room turn finishes its pass through the selected members during an operator pause. A held batch appears in `groups.state` with `driver_status.blocked`, `driver_status.counts.queued` and a nonempty `driver_status.hold_id`. Review the `message.user` entries in `groups.log` whose sequence numbers appear in `driver_status.queued_input_seqs`.

Refresh `groups.state` after the operator resumes. When `driver_status.can_resume` is true, send `groups.resume` with that `room_id` and `hold_id`. The result includes the number of messages released in `resumed`. A stale or wrong-room token returns `queue_changed`. Use `groups.stop` to discard the batch instead.

## Embedding

Call `SessionServerEndpoints.MapSessionServer` on a loopback-only Kestrel app after attaching the HTTP authentication middleware. The grant handler requires an authenticated principal or the verified bearer middleware marker used by `Hermes.Server`. WebSocket upgrades use their own single-use grant. Dispose the asynchronous session owner before the registry and agent host.

The optional `apiJobs` argument must use `api-routines.db` in the selected profile home. Leave it unset to disable the API job inbox. The [HTTP service](../../docs/Server.md) supplies the scheduler, registers each job's chat and starts polling.

```csharp
using var registry = new ApiSessionRegistry(host);
await using var sessions = SessionServerEndpoints.MapSessionServer(app, host, registry);
await app.RunAsync();
```

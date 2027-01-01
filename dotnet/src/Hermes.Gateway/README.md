# Hermes gateway client

`GatewayClient` connects to the [native .NET session owner](../Hermes.SessionServer/README.md) and to an installed upstream Hermes CLI that supports the canonical `gateway attach --json` protocol. Use one client per profile.

```csharp
using Hermes.Gateway;

await using var client = new GatewayClient();
await client.ConnectNativeAsync(
    new Uri("http://127.0.0.1:8642"),
    Environment.GetEnvironmentVariable("API_SERVER_KEY")!);

var chat = await client.CreateAsync();
var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
client.Received += item =>
{
    if (item.SessionId != chat.Id) return;
    if (item.Type == "message.delta") Console.Write(item.Text);
    if (item.Type == "message.complete") done.TrySetResult(item.Payload.GetProperty("status").GetString()!);
};
client.Disconnected += error => done.TrySetException(error);
var receipt = await client.SubmitAsync(chat.Id, "Summarize this conversation.");
var outcome = await done.Task;
var stored = await client.ResumeAsync(chat.Id);
```

To use an installed upstream owner, replace the connection call with `await client.ConnectLocalAsync("hermes", "default");`. The client asks the CLI for an interactive grant using literal arguments. It never writes the private ticket into a URL. For a manually supplied remote WebSocket use `ConnectAsync(wssEndpoint, ticket)` and supply a fresh grant to `ReconnectAsync(ticket)`.

## SSH gateway

Use SSH to open a chat on a machine that already has Hermes installed. The remote owner runs the model and tools. Workspace paths refer to that machine. SSH attachment does not copy files, install software or update the remote installation.

1. Verify the server’s host key independently and configure noninteractive public-key authentication. The account must be able to run Hermes and forward a TCP channel to the owner’s loopback port. Choose a trusted OpenSSH client on your `PATH`. Its configuration controls aliases, login identities, jump hosts and proxy commands.
2. In **Connect to Hermes**, choose **SSH gateway**. Enter a hostname, IP address or SSH alias, optionally prefixed by `user@`. Leave **Port** blank to use your SSH configuration. Enter a bare IPv6 address without brackets. Keep the port in its own field.
3. Choose the remote **Hermes profile**. An empty field explicitly selects `default`. Profile names preserve case. **Remote executable** accepts `hermes` or an absolute or `~/` path to the executable without spaces, shell expansions or extra arguments.
4. Choose **Connect**. Leave **Start the remote gateway if needed** clear to attach to a running owner. Enabling it requests a capability probe on every connection and reconnect. A compatible upstream owner can then start through `gateway attach --start`. The client suppresses startup in a Windows service session and stops on an invalid probe.

For the [native owner](../Hermes.SessionServer/README.md), start `hermes-dotnet serve` on the remote host first. Its default profile is `api`. Use the absolute remote path to `hermes-dotnet` and leave startup disabled. Its remote `gateway attach --json` process must already have the server's `API_SERVER_KEY` in its own environment. The local client does not send its API key over SSH. See [terminal examples](../../docs/CLI.md#gateways-over-ssh).

```csharp
using Hermes.Gateway;

GatewayClient.ValidateSshAddress("operator@lab", profile: "research");
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var token = stop.Token;
await using var client = new GatewayClient();
await client.ConnectSshAsync("operator@lab", profile: "research", cancellationToken: token);
var sessions = await client.ListAsync(cancellationToken: token);
await client.ReconnectAsync(token);
```

`ValidateSshAddress` checks the fields without starting a process or looking up the host. For HTTPS bookmarks, `ValidateRemoteAddress` validates the URL and returns a normalized base URI without making a network request. Saved addresses omit credentials and the SSH startup choice. Drafts are scoped by the entered SSH destination including the user, optional port, executable, selected profile and verified profile ID. Use a distinct alias when moving to a different backend.

The client uses OpenSSH in batch mode, requires a trusted host key and disables password prompts, agent forwarding, X11 forwarding, configured port forwards and connection sharing. Each attach requests an interactive ticket for the selected profile. The WebSocket uses a private `ssh -W` channel to the returned loopback port, with no local listener. The ticket travels in the upgrade subprotocol. It stays out of URLs, process arguments and settings.

Reconnect closes the prior channel, requests a fresh grant and checks the owner and profile before restoring chats. A repeated ticket or a different profile stops recovery. Cancelling a connection attempt stops its SSH commands. Closing the client releases its channel and leaves the shared gateway running. A refused key or a failed attach requires correcting the SSH configuration, executable, profile or owner status. There is no automatic switch to a different backend.

## Remote Hermes servers

The remote owner runs the agent and keeps its conversation history. Use a server you trust with your chat and tool requests.

1. In **Connect to Hermes**, choose **Remote Hermes server**. Enter the HTTPS base URL, including any reverse proxy prefix. Use HTTP only for loopback. Omit the `/api/ws` suffix, query, credentials and fragment.
2. If a proxy protects the server, expand **Access proxy headers**. Enter both Cloudflare Access client fields or a proxy API key as needed. **Check server** sends these optional headers to `GET /api/status` and suggests a credential type. Checking the server does not prove that your Hermes credentials work.
3. Choose **Session token** for a provisioned dashboard token or **Bearer token** for an existing remote access token. Enter the credential and choose **Connect**. The access token must belong to this gateway. [Nous inference approval](../../docs/Portal.md) is a separate sign-in.
4. Choose **Reconnect** to obtain a new one-use ticket. Choose **Return to this device** to dispose the connection. Enter a new token to start another connection after an access token expires.

The desktop clears the credentials when you change the address or authentication selection. The client keeps a private copy for reconnects in memory only. The [terminal client](../../docs/CLI.md#api-gateway-messaging-and-editors) can read remote credentials from dedicated environment variables.

```csharp
using Hermes.Gateway;

var address = new Uri("https://gateway.example.com/teams/blue");
var status = await GatewayClient.DiscoverRemoteAsync(address);
Console.WriteLine($"Hermes {status.Version} suggests {status.SuggestedAuthentication}");

await using var client = new GatewayClient();
var token = Environment.GetEnvironmentVariable("HERMES_REMOTE_SESSION_TOKEN")
    ?? throw new InvalidOperationException("Set the remote session credential.");
await client.ConnectRemoteAsync(address, token, RemoteGatewayAuthentication.SessionToken);
var sessions = await client.ListAsync();
```

For a bearer, use `RemoteGatewayAuthentication.Bearer`. Both calls accept an optional `proxyHeaders` dictionary with `CF-Access-Client-Id` and `CF-Access-Client-Secret` together, `X-Api-Key`, or both. Other header names, duplicates and control characters are rejected. Proxy secrets travel with HTTP checks, ticket requests and the WebSocket upgrade to the chosen server.

| Server | Authenticated ticket request |
| --- | --- |
| Upstream gateway with sign-in enabled | `POST /api/auth/ws-ticket` |
| Upstream private Webapp with a session token | `POST /api/webapp/socket-ticket?socket=gateway` |
| Native loopback .NET server | `ConnectNativeAsync` uses `POST /api/gateway/attach` |

Remote attachment sends the chosen credential on the status and ticket requests as `X-Hermes-Session-Token` or `Authorization: Bearer`. The WebSocket presents only a fresh ticket via the Hermes subprotocol, plus any configured access proxy headers. The URL keeps the same host, port and path prefix. Redirects, cookies, automatic proxy routing and server-supplied replacement endpoints are disabled. Reconnect stops if the authentication requirement or profile changes.

Configure reverse proxies to pass through the WebSocket subprotocols and skip caching the status and ticket routes. The client refuses a repeat of the last ticket. Desktop draft storage follows the gateway path and profile, so rotating a credential for the same profile keeps its drafts.

An upstream server that accepts only a reusable `?token=` query cannot use this connection method. Choose a server with ticket support or attach locally through its installed CLI. A successful connection also requires the canonical Hermes session authority.

## Inspecting a chat’s context

Use `ContextBreakdownAsync` for a read-only estimate from the owner that runs the chat.

```csharp
var report = await client.ContextBreakdownAsync(chat.Id);
foreach (var category in report.Categories)
    Console.WriteLine($"{category.Label} · {category.Tokens:N0} estimated tokens");
if (report.ContextMax > 0)
    Console.WriteLine($"{report.ContextUsed:N0} of {report.ContextMax:N0} tokens");
if (report.HasBudgetDetails)
    Console.WriteLine($"{report.Headroom:N0} tokens available before the input limit");
```

`EstimatedTotal` is the category sum. The owner's `ContextUsed` can instead reflect a measured provider reading or that reading plus an estimate of subsequent messages. Check `ContextSource` and `ContextEstimated` when displaying it. An upstream owner can return empty categories before the first turn and a zero maximum when the window is unknown.

The client uses local labels and colors for the eight main-branch categories. It rejects duplicate categories, invalid counts, inconsistent totals and conflicting session or profile identifiers. It omits free-form peer metadata, including file paths and cache diagnostics. Cancellation stops only the pending read.

The [native owner](../Hermes.SessionServer/README.md#context-usage) negotiates additional budget counters. Read them only when `HasBudgetDetails` is true. In this mode an overfull prompt keeps its full estimated size, so `ContextPercent` can exceed 100. Detailed local message, toolset and skill tables are unavailable over the gateway.

## Scheduled deliveries and plans

The inbox belongs to the connected gateway profile. Listing items leaves their read state unchanged. A change to that state is visible to other clients of the same owner.

```sh
hermes-dotnet gateway inbox --limit 20 --json
hermes-dotnet gateway read SESSION_ID
hermes-dotnet gateway unread SESSION_ID
hermes-dotnet gateway todos SESSION_ID --format json
```

Use the delivery's session ID from the inbox. The job ID identifies the schedule and can be shared by multiple runs. Each command accepts the usual connection options, including `--origin`, `--executable`, `--remote` and `--ssh`. Bare `hermes-dotnet inbox` still opens the local routine inbox.

The inbox JSON includes `items` and `unreadCount`. A successful change returns `sessionId` and the acknowledged `unread` value. The plan command, also available as `gateway plan`, reports `sessionId`, `running`, `revision` and `todos`. A missing plan yields revision zero and an empty array. A running session can be inspected without interrupting the turn. No command in this group submits a model prompt.

Type `/plan` inside interactive gateway chat to see the latest plan from the session snapshot and subsequent events. It works without fetching history or sending a message. The existing `/todos` input continues to go to the gateway.

```csharp
var page = await client.ListInboxAsync(limit: 20);
Console.WriteLine($"{page.UnreadCount} unread");
foreach (var entry in page.Items)
    Console.WriteLine($"{entry.DeliveredAt:g} · {entry.JobName} · {entry.Preview}");
```

Use the selected entry's `SessionId` with `ResumeAsync` to open its chat. Call `SetInboxReadAsync(entry.SessionId)` to mark it read or pass `read: false` to mark it unread. The returned boolean is the owner's **unread** flag. Refresh the inbox if the acknowledgement is lost. Lists default to 50 entries and accept limits from 1 to 200. The unread count covers the most recent 200 deliveries, so it can exceed the requested page size.

The [native owner](../Hermes.SessionServer/README.md) exposes its API job inbox only for an eligible chat-only server. It checks each result against the API's records. An upstream owner can also return running items. An unavailable inbox or refused operation can raise `GatewayRpcException`. Keep local routine results separate from a remote owner's inbox.

`ListAsync` preserves optional picker metadata from the owner. `Workspace` can be a repository root while `Cwd` points to a nested directory. `GitBranch`, `LastReply` and `LastReadAt` may be absent. Use the explicit `Unread` flag for the badge. A zero read watermark maps to `DateTimeOffset.UnixEpoch`.

`GatewaySnapshot.TodoState` is the plan as of session creation, resume or reconnect. When present, it supplies the ordered tasks, parent IDs, status and a revision. A null value means no usable plan was provided. An empty task list at a positive revision clears the plan. A malformed optional plan cannot block access to the transcript.

For a plan report, `ResumeSummaryAsync(sessionId)` requests `omit_messages: true` and subscribes to the session. It skips transcript paging, ignores any inline messages and leaves open requests in the snapshot unanswered. The summary’s empty `Messages` collection says nothing about the actual transcript length. This mode survives reconnect and replay gaps. Use `CurrentPlan(sessionId)` for the latest accepted revision of an already mounted chat. Call `ResumeAsync` when you need the full conversation.

## Selecting, naming and branching a chat

Use `BrowseAsync` for a picker. The first call combines the original owner's live feed with one stored page. A native owner serves both from its stored page. Choose a page size from 1 to 200 rows. The default is 50. Keep the opaque `NextCursor` with the same search, page size and connection. A new search or reconnect starts a new list. The client deduplicates IDs across pages and limits a search to 1,000 stored pages and 20,000 distinct chats. Narrow the search when the owner has more.

```csharp
var page = await client.BrowseAsync("planning", limit: 25, cancellationToken: token);
if (page.More)
    page = await client.BrowseAsync("planning", 25, page.NextCursor, token);

// Pass the actual row the operator selected.
var row = page.Sessions[chosenIndex];
var opened = await client.OpenSessionAsync(row, token, pageLimit: 100);
```

`OpenSessionAsync` opens the selected ID. It rejects a reconstructed row, a selection from another connection and an unexpected returned ID or title. A native selection token also detects changes to the underlying session. If the selection expires, refresh the list and let the user choose again. A nonzero `pageLimit` requests a recent transcript when supported. The optional `beforeEvents` callback runs before queued events are released.

| Intent | Call |
| --- | --- |
| Inspect an ID or title without mounting | `ResolveSessionAsync(name, token)` returns a row or null |
| Open an existing name | `OpenNamedAsync(name, cancellationToken: token)` |
| Reopen or create, with disclosure | `OpenNamedAsync(name, createIfMissing: true, cancellationToken: token)` |
| Require a new named conversation | Check `SupportsExclusiveCreate`, then use `CreateNamedAsync(name, token)` |
| Resume the most recent terminal chat | `ResumeLatestAsync("cli", workspace, token)` or use `"tui"` |
| Start an unnamed terminal chat | `CreateAsync(cancellationToken: token, source: "cli")` |

A literal ID wins over a title. Otherwise the owner can select the newest numbered continuation, such as `Planning #2`. Open a picker row by its ID to choose a particular sibling. Names accept at most 100 Unicode characters after whitespace normalization. Hidden control characters are rejected.

**Check `NamedCreated` before sending.** A verified new chat returns true. An existing selection returns false. The original owner can reopen a matching chat on `session.create` and supplies no creation guarantee. Its resolve-or-create result has `NamedCreated == null`. Show the returned chat before continuing. `CreateNamedAsync` refuses owners without the explicit create-only capability.

Prepare each edit before displaying its editor. Send the reviewed handle once, with the title the operator chose.

```csharp
var review = client.PrepareBranch(opened.Id, throughMessageId: lastReviewedRowId);
var childId = await client.BranchAsync(review, "Alternative plan", token);
var child = await client.ResumeAsync(childId, token);
var rename = client.PrepareRename(child.Id);
await client.RenameAsync(rename, "Revised plan", token);
```

Omit the boundary for the complete branch. Supply a durable message ID for an inclusive cut. A branch returns a separate chat ID. The client never sends a prompt as part of these operations. The review is bound to the current connection, mount, revision and execution generation. Reopen the editor if the conversation changes. If a reply is lost, inspect the owner first. An explicit identical edit can retrieve the original receipt with its original request ID and fences. A different edit or rewind stays blocked while the first outcome is unknown. Reconnecting never replays an edit automatically.

**Compatibility check.** A Release client connected to an isolated original main owner with a synthetic loopback provider. A repeated title reused the existing chat. Latest CLI selection, a named branch with both transcript rows, the next numbered branch, rename and three distinct picker rows at one row per page all passed. A direct protocol replay returned the same child. That owner returned a generic error for a duplicate branch title, so inspect the chat before acting on a failed rename or branch.

## Opening a recent transcript

Use `ResumeRecentAsync` for an interactive chat. It subscribes to events and opens the newest page. The default request is 100 rows, with a range of 1–500. An owner that lacks `session-transcript-v1` uses the ordinary full resume. An authorization failure stops the read.

```csharp
var snapshot = await client.ResumeRecentAsync(sessionId, 100, token);
var rows = snapshot.Messages.ToList();
var earlier = snapshot.OlderCursor;

// On a request for earlier messages
if (earlier != null)
{
    var page = await client.ReadOlderAsync(earlier, token);
    if (page.Reset)
    {
        snapshot = await client.ResumeRecentAsync(snapshot.Id, 100, token);
        rows = snapshot.Messages.ToList();
        earlier = snapshot.OlderCursor;
    }
    else
    {
        rows.InsertRange(0, page.Messages);
        earlier = page.OlderCursor;
    }
}
```

In Avalonia, enqueue the snapshot and live events on the same dispatcher. Pass `beforeEvents: snapshot => Dispatcher.UIThread.Post(() => Apply(snapshot))` to `ResumeRecentAsync` to queue the initial state first. This callback runs synchronously once on a successful open, including a full fallback. It must return immediately. Apply that snapshot once. For a live reply, render `PartialAssistant` after the saved messages and append further deltas to it.

An earlier page contains only transcript rows and their metadata. Prepend it in the returned order while retaining the current stream, drafts, open questions and queue. Check that the selected chat and its displayed cursor are still current after each await. A null `OlderCursor` means the oldest row has been reached. Use one read at a time. A cancelled read can retry the same cursor. A successful read, another mount, detach or reconnect expires it. A reset returns no rows to prepend. Refresh from the newest snapshot.

The client follows `session.transcript` with `order: "latest"`. The store’s message count can differ from the display count after filtering or compaction. Main can return up to 64 additional tool rows to keep a result with its call. A compaction handoff is a system row. A positive `ChatMessage.Sequence` is the owner’s durable row ID. Keep the display order even when these IDs go backwards. Zero means no durable ID, which is common for upstream tool results. The client preserves tool context when the owner omits the result text. `PreviewSequences` marks oversized rows whose text is incomplete. `SubmissionIds` ties visible user rows to their original input.

The native owner returns a cursor pinned to the last durable row at attach time and includes any active draft separately. Main can resolve an older physical segment to a different canonical session ID. Its newest page can include a user row committed just after attach. The corresponding `message.start` still acknowledges the submission, with empty `Text` to avoid a duplicate bubble. Reconnect restores the newest page with the same limit. When the owner omits the active reply, the client can retain up to one million UTF-16 code units it already saw for that turn. A new viewer cannot recover earlier deltas the owner never supplied.

## Asking a side question

Use `/btw QUESTION` during a connected chat to ask about the current conversation without adding a parent turn. This sends a separate model request through the connected owner and can incur charges. A side question can finish after the parent has moved on. Read it in the context of the conversation when you asked.

**On pinned main, other authorized viewers of the same session can receive both the question and the answer.** The upstream owner publishes `btw.complete` on the parent event stream. The native owner advertises `dotnet-session-btw-v1` and sends a transient reply to the requesting subscription. Check `PrivateSideReplies` before sending. Even a private reply still involves the operator's configured provider.

```csharp
// Use the chat already mounted on this client.
if (!client.PrivateSideReplies && !userAcceptedSharing) return;
var answer = await client.AskSideQuestionAsync(chat.Id, question, token);
Console.WriteLine(answer.Text);
```

`SupportsSideQuestions` is null until discovery. No model request is sent to check support. The typed client sends only `session_id` and plain `text`, up to 4,000 UTF-16 code units and 8,192 UTF-8 bytes. It rejects lines starting with `@file:` and never attaches staged files or switches to a local model. A separate viewer can mount the parent with `ResumeSummaryAsync` first.

The client matches the connection, profile, parent mount, exact question and owner-acknowledged task ID even when the answer arrives first. It returns a `GatewaySideAnswer` directly to the caller. Unrelated or replayed side answers never enter `Received`, the parent transcript, its queue or pending approvals. The client can wait for up to 16 side questions and background tasks combined. Owners may impose tighter limits.

An explicit refusal raises `GatewayRpcException`. A reported failure returns a generic error without exposing server diagnostics. The client waits up to 30 seconds for an acknowledgement and 210 seconds overall. A lost acknowledgement or answer raises `GatewaySideQuestionException`. Its `TaskId` is present only after a verified acknowledgement. Cancellation stops the local wait. The remote provider might still be working. Reconnecting never resubmits a question. Asking again starts a separate request.

## Background tasks and private reviews

Use `/bg TASK` to ask the mounted owner to run a separate task. Use `/review` with an optional focus only when the owner advertises private reviews. Both operations can make billable requests to the owner's provider. Prepare the request before showing the consent dialog. Preparation sends nothing.

| What the operator must review | Pinned main | Opt-in native workspace |
|---|---|---|
| Available actions | Background tasks | Background tasks and reviews |
| Permissions | The owner's full launch policy and toolsets. The agent may run commands, edit files or use external services. | Read and search files in the approved workspace. Reviews also send recent saved dialogue to the model. |
| Storage and sharing | The agent saves a separate `bg_*` conversation. Other subscribed viewers can receive the result, even one marked silent. | Only the requesting subscription receives the result. The API retains task status and usage accounting. |
| Stop | Abandon the local wait. The task can continue. | Request cancellation of the exact admitted task on the original subscription. |

Show `Endpoint`, `Profile`, `Scope`, `SessionId`, `Workspace`, the full `Text` and the applicable permissions and sharing rules. The endpoint identifies the gateway, while the owner chooses the model provider. The short scope fingerprint distinguishes routes on the same origin. Treat every request where `PrivateReply` is false as shared.

```csharp
var request = client.PrepareBackground(chat.Id, taskText, review: isReview);
if (!await ConfirmWithOperatorAsync(request)) return;
var result = await client.RunBackgroundAsync(request, waitToken,
    admitted: taskId => RememberTask(request, taskId));
if (!result.Silent) ShowSeparateResult(result.Text);
```

Keep the original request through confirmation. A new mount or connection invalidates it. A request can be sent only once. The callback receives the owner-acknowledged task ID and should return promptly. If `request.CanCancel` is true, use `await client.CancelBackgroundAsync(request, taskId, token)` while that wait is live. A confirmed stop ends the wait with `OperationCanceledException`. Cancelling `waitToken` alone stops local waiting on either owner.

`SupportsBackgroundTasks` is null when support is unknown. Main has no discovery flag. Only the [native owner](../Hermes.SessionServer/README.md) with `--workspace DIR --allow-background` advertises `dotnet-session-background-v1` and `dotnet-session-review-v1`. The client checks both before sending a review. Unsupported operations never fall back to a normal prompt, a different gateway or local inference.

The client sends plain text up to 4,000 UTF-16 code units and 8,192 UTF-8 bytes. File and folder references, hidden controls and attachments are excluded. Results are bounded to 16,384 UTF-16 code units and 32,768 UTF-8 bytes. A silent result contains no display text. A reported failure omits the owner's diagnostics. The wait allows 30 seconds for admission and 330 seconds overall. A lost acknowledgement or result raises `GatewayBackgroundException`, with `TaskId` when known. Neither reconnection nor event replay resubmits work or revives a cancelled wait.

**Compatibility check.** The Release client ran three tasks on an isolated copy of pinned main with a loopback provider. A fresh chat, a chat with prior dialogue and a silent task each produced one provider call and two stored rows in a separate task session. The prior dialogue was absent from that task's provider input. A second viewer saw all three completion events. The parent admissions, transcript, revision and execution generation stayed unchanged. The client suppressed the silent text.

## Inspecting and directing subagents

Use `gateway agents SESSION_ID` for one roster or add `watch` to follow active workers. Use `tail CHILD_ID` or `transcript CHILD_ID` after the session ID to read the selected child. The tail and transcript can contain private text and tool output. Open either only on an explicit request. The commands `steer CHILD_ID TEXT` and `stop CHILD_ID` act on the selected live child. A parent can appear idle while background children still run.

For a separate status viewer, request a summary mount. In an open chat, use the existing mount.

```csharp
var chat = await client.ResumeSummaryAsync(sessionId, token);
var roster = await client.ListSubagentsAsync(chat.Id, token);
foreach (var child in roster.Subagents)
    Console.WriteLine($"{child.SubagentId}  {child.Status}  {child.ToolCount} tools");
```

`SupportsSubagents` stays null until discovery. A native owner may advertise `dotnet-session-subagents-v1`. The client learns support from a successful list and treats a method refusal with code `-32601` as unavailable. A Python managed worker can refuse `unsupported_projection` for a single session. Stop polling that session. Discard a read if the parent generation changes during it and refresh the roster. A roster read never fetches a transcript or tail.

`Subagents` contains live entries, including nested children. `LastTool` names the most recently started tool. `Delegations` reports recent failed background tasks. `Outcomes` holds durable task statuses by delegation ID and zero-based task index. Pinned main omits child IDs in these outcomes. Never derive a control target from a goal, an outcome, or a task number. The native owner may return child IDs for reading a saved final summary.

On the parent subscription, `GatewayEvent.Subagent` carries metadata for `subagent.spawn_requested`, `subagent.start`, `subagent.progress`, `subagent.thinking`, `subagent.tool` and `subagent.complete`. Use these as refresh signals. A background child can finish after the parent and omit its generation. Child events cannot change the parent generation, settle its approvals or append to its draft.

`ReadSubagentTailAsync(child, token)` requests at most the last 16 KiB while the child is live. An unavailable tail is empty. The native server supplies activity descriptions. For saved rows, use `ReadSubagentTranscriptAsync(chat.Id, child.SubagentId, cursor, 100, token)` with a null cursor first. This calls `session.transcript` under the mounted parent with `order: "oldest"` and never opens a child as a new chat. Replace displayed rows on `Reset`. Otherwise append in response order. An unavailable child clears the view. Poll the returned `NextCursor` while the detail stays open. An empty page means caught up, and the same cursor can return new messages later. In a native workspace a running child has no saved rows yet. A successful child can publish a single final summary. `PreviewSequences` marks oversized rows. Keep this cursor separate from the parent’s `OlderCursor`.

Pass the reviewed entry directly to `SteerSubagentAsync(child, text, token)` or `InterruptSubagentAsync(child, token)`. The client verifies the connection, mount, generation and a fresh owner roster. Steering accepts up to 4,000 UTF-16 code units and 8,192 UTF-8 bytes. `Queued` confirms acceptance only. A child can finish before reading it. `Found` confirms that the owner located a child to interrupt. Check the subsequent status for the outcome. The native owner receives an execution generation and a unique steering request ID. Main accepts the parent and child IDs and the steering text only. If a reply is lost, inspect current status before deciding whether to send another command. The client never resends a control automatically. Reconnect and remount invalidate earlier selections and cursors.

## Rewind a connected conversation

Mount the chat first. `PrepareRewindAsync` requests a fresh, complete owner snapshot. The user must confirm the specific prompt and how many turns the rewind will remove. A successful rewind removes that prompt and everything after it from the active history. The caller can place the recovered text in a draft. Sending it again requires a separate action.

```csharp
var selected = await client.PrepareRewindAsync(chat.Id, turnsBack: 2, cancellationToken: token);
if (selected != null && await ConfirmAsync(selected.Text, selected.TurnsBack))
{
    var result = await client.RewindAsync(selected, token);
    ApplySnapshot(result.Snapshot);
    SetDraft(result.Text);
}
```

Positive positions count from the newest active human prompt. Negative positions count from the oldest, starting at `-1`. Zero and out-of-range positions return null. To address a specific durable row, use `targetMessageId: row.Sequence`. A prompt picker can call `PrepareRewindsAsync` for up to 200 eligible selections in newest-first order. `Number` is the one-based position from the oldest prompt. `Total` includes active prompts with attachments even though the picker leaves them out. Each selection is bound to the owner, profile, mounted session, revision and execution generation that supplied it.

The client requires an idle chat and a complete untruncated text prompt. A missing durable row ID, media part, attachment reference, annotated text or preview prevents that prompt from being used. The client never reads file references from the owner. It will refuse an unsupported latest turn without silently selecting an earlier one. A server that supplies only a paged transcript cannot support this selection safely.

The wire operation is `session.mutate` with `operation: "rewind"` and a payload containing only `target_message_id`. Use the typed selection instead of passing this operation to `MutateAsync`. If delivery is uncertain, including a timeout, cancellation after sending, or `outcome_unknown`, inspect `PendingRewind(chat.Id)`. After the operator explicitly chooses to reconcile that selection, call `RewindAsync` with that same handle. It repeats the exact request ID, row and original revision and generation until a valid receipt arrives. With `Committed` and `Pending` both true, only the transcript refresh remains. A conflicting edit cannot replace an unresolved request.

Reconnect never issues a mutation. A matching owner can recover the in-memory request. Detach, a different owner process or profile, a redirected session, or client disposal expires it. After such a change, inspect the current chat before confirming another cut. A definitive refusal also requires a fresh selection.

For Avalonia, enqueue the snapshot through the optional `beforeEvents` callback on the preparation and confirmation calls, as for `ResumeRecentAsync`. A confirmed replacement and the `session.snapshot` delivered to other viewers carry `Rewound = true`. Discard older page cursors and replace the displayed history, including any reading view. Other viewers receive a validated snapshot without the removed prompt from the update event.

## Existing goals, loops and heartbeats

These controls belong to the gateway that owns the session. Open an existing chat with `ResumeAsync` or `ResumeSummaryAsync` first. The latter lets a report inspect cards without downloading the transcript.

```csharp
var cards = await client.ReadControlAsync(chat.Id, token);
if (cards.Goal is { } goal)
    Console.WriteLine($"{goal.Title} · {goal.DisplayStatus} · {goal.TurnsUsed}/{goal.MaxTurns} turns");
if (cards.Loop is { } loop)
    Console.WriteLine($"{loop.Prompt} · {loop.Cadence} · {loop.DisplayStatus}");
if (cards.Heartbeat is { } heartbeat)
    Console.WriteLine($"{heartbeat.Prompt} · {heartbeat.Cadence} · {heartbeat.DisplayStatus}");
```

`SupportsSessionControls` starts as null. A valid read or event makes it true. An RPC method-not-found response (`GatewayRpcException.Code == -32601`) makes it false. Main does not advertise these methods through `runtime.describe`. Some older gateways can read cards but cannot change them. Check `SupportsSessionControlActions` separately. It stays unknown until an operator tries an action, unless reads are already unsupported. The native session server currently has no goal or loop scheduler. An unsupported read is different from a successful empty snapshot.

The complete card set arrives in `session.control.read` replies and `session.control.update` events. A null card removes that card. `IsEmpty` clears the whole display. `CurrentControl(sessionId)` returns the latest accepted snapshot or null when none is available in this mount. Times are Unix seconds, with zero used for missing loop times. `Revision` is an opaque equality token. Updates can share timestamps, and a clear can retain a nonzero timestamp.

For a user-selected action, keep the exact snapshot displayed when the user made the choice. Check `cards.Can(action)` for the state of that card. The owner checks permissions and may reject changes to a history-only or messaging-owned chat.

| Card | Actions | Additional arguments |
| --- | --- | --- |
| Goal | `GoalEdit`, `GoalPause`, `GoalResume`, `GoalClear`, `GoalUnwait` | `GoalEdit` takes `text`. `GoalUnwait` releases an active wait barrier. |
| Goal criteria | `SubgoalAdd`, `SubgoalRemove`, `SubgoalClear` | Add takes `text`. Remove takes a one-based `index` from the displayed list. |
| Loop | `LoopPause`, `LoopResume`, `LoopStop` | No arguments. |
| Saved heartbeat | `HeartbeatPause`, `HeartbeatResume`, `HeartbeatClear` | These actions target the legacy heartbeat directly. |

```csharp
// In the operator's confirmed Add button handler
var result = await client.ApplyControlAsync(cards, GatewayControlAction.SubgoalAdd,
    text: criterion, cancellationToken: token);
cards = result.Control;
```

Editing and adding send the expected goal title and, when available, the original numeric creation time. Before every change the client rereads all cards, checks the selected snapshot against the fresh state and checks again for updates before sending. Main accepts no general revision precondition for these RPCs. Another writer can still race an unguarded operation. In particular, main routes `loop.stop` to a saved heartbeat when the loop is already done. The client blocks that combination. Goal check commands are shown for inspection. No command execution or check editing is exposed by this client.

**Resuming automation can cost money.** An owner can schedule loop or heartbeat work immediately. Resuming a goal can return a `send` directive after the goal itself has resumed. The client waits for a separate, explicit decision before sending that model turn. For an `exec` result, show the owner's output and resulting state.

### Continuing a resumed goal

Keep the original `GatewayControlResult` in memory while the operator reviews the proposed turn. Offer a separate action only when `client.CanSubmitGoalResume(result)` is true. Let the operator inspect the exact text that would be sent to the provider. Goal evaluation can involve an additional provider request. Dismissing the review leaves the goal's changed state on the owner and sends no prompt.

```csharp
// Only in the confirmation handler for this reviewed result
var receipt = await client.SubmitGoalResumeAsync(result, token);
```

The client checks the goal's creation time, title and status, the `/goal resume` display label, and the token’s Unicode character count and SHA-256 digest. It rereads the cards and sends the exact generated text and `goal_resume` token together through `prompt.submit`. The display label stays local. Never forward a generated continuation through ordinary input, image upload or queue controls. Those paths do not carry the token. An unrecognized token can cause upstream to treat the generated prompt as ordinary user text. `Dispatch.Message` and `Dispatch.GoalResume` are excluded from default JSON serialization. Keep both out of logs.

The result is bound to this client and mount. A copied, edited, stale or already submitted result cannot start another turn. A known queue hold blocks continuation because upstream treats new input as a request to release held work. A hold arriving after the final check can still race the send. If the owner accepts the turn, check its receipt for settlement. The owner checks the goal round again when it drains the queue and can refuse a stale continuation.

After a lost acknowledgement or cancellation, refresh before deciding what to do next. A change might already have landed. A continuation is spent at transmission, even when its reply is lost. Use the submission ID from `GatewaySubmissionException` to reconcile an uncertain receipt. Reconnecting never repeats an action. It invalidates the old snapshots, as does a fresh mount. Read the cards again after `session.snapshot`.

## Events, controls and reconnects

Callbacks run on a worker thread. In Avalonia, enqueue UI updates with `Dispatcher.UIThread.Post`. Keep callbacks short and avoid synchronous waits on the client.

| Event | How to handle it |
| --- | --- |
| `message.start` | `Text` holds the user text. `Payload.user_submission_id` identifies an optimistic message when available. |
| `message.delta` | Append `Text` to the current streaming segment. |
| `message.interim` | Seal the segment before tool activity. |
| `tool.start`, `tool.complete` | Use `Payload.tool_id` to associate the tool name with its result. |
| `todo.updated` | Replace the matching session's plan with `TodoState`. The client ignores older revisions and malformed plan updates. |
| `session.control.update` | Replace the three cards together with `Control`. Use the latest snapshot when opening an editor. |
| `approval.request`, `clarify.request` | Show the attached `GatewayPrompt` and pass that exact instance to `RespondAsync`. Only send an approval after a human decision. |
| `message.complete` | If `IsQueueSettlement`, retire only the indicated `ReceiptId`. Otherwise read `Payload.status` for `complete`, `interrupted` or `error`. Final text replaces the streamed segment. |
| `session.info` | When present, replace the queue from `Pending` and the hold state from `QueueHeld`. Each field can be absent on unrelated updates. |
| `session.snapshot` | Replace prior state with `Snapshot`. Rebuild any pending question UI from this snapshot. |
| `session.unavailable` | The gateway can no longer resume this session. Keep other chats active. |

Use `ListAsync` for live and stored sessions. `RenameAsync`, `ArchiveAsync` and `BranchAsync` use the last observed revision. `InterruptAsync` targets the current execution generation. `RequestAsync` provides access to additional methods offered by the connected owner.

A `GatewayReceipt` separates your submission ID from the server’s admission ID. If the transport loses a submission acknowledgement, `GatewaySubmissionException` retains the submission ID for reconciliation. Reconnect restores mounted chats and replays missing events without resubmitting input. Keep stable IDs in the caller if recovery must span application restarts. Confirm the result before explicitly retrying a submission or mutation.

## Steering and the queue

Read `var reviewed = await client.ReadQueueAsync(sessionId, token)` before displaying choices. Keep that object through the operator’s decision. A command uses the selected admission ID and the original execution generation. A remount, reconnect or successor turn invalidates the selection. Each review allows one write. After a refusal, cancellation or lost reply, inspect the queue and receipts again. The client never replays a queue operation on reconnect.

`Pending` includes the parent and transfers in progress. `Queued` contains only the still-waiting rows in order. Match identical prompts by `AdmissionId`. `AttachmentCount` is null when the owner omits it. Main supplies this view through the mounted snapshot and subsequent `session.info` events. Reading it does not remount the conversation. A native owner advertising `dotnet-session-queue-v1` also answers `prompt.queue_snapshot`.

When `CanControlTurn` is true, use `SteerAsync(reviewed, text, token)` or `InterruptAsync(reviewed, holdQueue, token)`. Both owners check the generation. Native controls additionally name the active admission and hold state. Request a hold only when `SupportsQueueHold` is true. It stops the parent and parks waiting work. If the reply contains `hold_stored: false`, the hold lasts only while that gateway process survives.

A `queued` steering reply means the owner accepted an in-memory correction. Keep the draft until its `submission_id` is confirmed by `message.start` or `GatewaySnapshot.SubmissionIds`. The latter maps saved user row sequences to their submission IDs when the owner supplied them. A `rejected` reply with `delivered: false` confirms non-delivery. A rejection without that flag or a lost acknowledgement leaves delivery uncertain.

| Reviewed operation | Availability and effect |
|---|---|
| `ReplaceQueuedAsync(reviewed, id, text, token)` | A row advertising `replace` can be replaced at the FIFO tail under a new ID. Main checks that this particular admission is still queued. |
| `EditQueuedAsync(reviewed, id, text, token)` | Native `CanEdit` replaces the admission in place, preserving attached images. |
| `MoveQueuedAsync(reviewed, id, position, token)` | Native `CanEdit` uses the final zero-based index in `Queued`. |
| `RemoveQueuedAsync(reviewed, id, token)` and `ClearQueueAsync(reviewed, token)` | Native `CanRemove` cancels one or all reviewed waiting admissions. Active and transferring rows stay untouched. |
| `EnqueueAsync(reviewed, text, token)` | Native `CanEnqueue` appends text during a turn or hold and preserves the hold. A normal `SubmitAsync` can release held work. |
| `SteerQueuedAsync(reviewed, id, token)` and `SendQueuedNextAsync(reviewed, id, token)` | Native rows advertising `steer` or `send_next`. The former transfers text to the active parent. The latter prioritizes the selected row and can interrupt that parent. |
| `ResumeQueueAsync(reviewed, token)` | Native owners release the reviewed held queue. |

Native queue changes check the waiting IDs in order, execution generation, hold state and any reviewed active admission. The owner allows 12 waiting or transferring entries and up to 262,144 UTF-16 code units per text, subject to aggregate storage limits. Interactive CLI, GUI and TUI sessions support in-place edits and moves. API and one-shot sessions also support removal and clearing. A successful edit returns the new receipt in `GatewayQueueUpdate.Receipt`. The `Removed` IDs identify retired admissions.

Older overloads taking a receipt or session ID remain available for protocol compatibility. Main’s queued transfer, send-next and resume methods cannot check the reviewed generation or the full order. Its `prompt.cancel` can interrupt an admission that has already started. Do not use these as fallbacks for conditional actions. For an independent turn that interrupts one named admission after acceptance, use `SubmitInterruptingAsync` with its receipt.

When a transfer is in progress, `pending.Steering` is true. Read `ReceiptAsync` after completion to distinguish `steered` from `interrupted`. `SteerEvidence` can indicate whether an assistant response followed the correction. The [native server guide](../Hermes.SessionServer/README.md) describes the delivery and retry rules.

## Group chats

**Shared room text is routed to each selected member’s configured provider and can incur charges.** `GroupCapabilitiesAsync` returns the profiles this viewer may seat and the RPC methods available on this owner. Check `Driver` before sending or stopping work. Creation accepts two to six distinct local profiles. Only offer disband after explicit confirmation.

```csharp
var capabilities = await client.GroupCapabilitiesAsync();
if (capabilities.Driver && capabilities.Methods.Contains("groups.list"))
{
    foreach (var room in await client.ListGroupsAsync())
    {
        var state = await client.GetGroupAsync(room.Id);
        foreach (var item in state.Events.Where(e => e.Kind is "message.user" or "message.member"))
            Console.WriteLine($"{item.Actor}  {item.Text}");
    }
}
```

Pass `LastSequence` into the next `GetGroupAsync` call to read changes. Refresh on `groups.changed` and poll when using an owner without notifications. Include activity entries in the cursor even when displaying only chat messages. For an explicit retry use the same event ID and text with `SendGroupAsync`. Calls to `StopGroupAsync` and `DisbandGroupAsync` affect the whole room.

A native owner may return a held queue. If the driver advertises `groups.resume`, match `QueuedInputSequences` to the room’s user messages. Show every held message in order and the full roster before requesting approval. When `CanResume` is true, call `ResumeGroupAsync(room.Id, state.HoldId)` with the exact hold ID from that review. The owner rejects a changed queue and a reused hold. Refresh after an uncertain result. A room viewer cannot remove the operator’s pause. An older gateway can still supply regular group history without this extension.

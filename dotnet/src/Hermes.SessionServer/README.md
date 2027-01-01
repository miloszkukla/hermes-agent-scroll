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

A workspace launch enables reads, searches, clarification requests and individually approved writes or patches on the WebSocket. A connected viewer with the API key can approve a write. Keep that key private. Each question expires after five minutes. The client cannot change the approved directory, add a model provider, enable unrestricted shell access or grant itself permanent approval. HTTP chat routes remain in chat-only mode.

The registry stores the original workspace and session IDs created through the API. A changed workspace or a private chat created outside the API does not become accessible through a profile name or a guessed session ID. On a workspace launch the WebSocket lists only sessions created for that same directory. Reusing the API root in another server process requires stopping the current owner first.

## Transport and recovery

1. Request `POST /api/gateway/attach` using the API bearer token. The result is a private grant. Keep it out of logs, URLs and persisted settings.
2. Upgrade `GET /api/ws` with the two WebSocket subprotocols returned by the grant. A ticket expires in 30 seconds and is consumed at most once. Browser origins, forwarding headers and non-loopback clients are rejected.
3. Read `gateway.ready` and `runtime.describe`. A new connection needs a new ticket. The [C# client](../Hermes.Gateway/README.md) performs these steps.
4. Create or resume a chat before submitting. Use stable IDs to identify create requests, submissions and edits across an explicit retry. The server records admission receipts before starting provider work. A lost connection does not cancel the owner’s turn.
5. On reconnect, use the saved replay epoch and sequence with `session.events.since`. An expired event window requires another `session.resume`. Large transcripts use `session.transcript` pages.

The API database keeps durable ownership, revision and admission records. After an unexpected restart a turn already executing can read `unknown`. Check the stored transcript before deciding whether to send a new prompt. Unstarted submissions reappear in a paused queue. The owner never resends an ambiguous turn automatically. Live events, approvals and unsubmitted image uploads have process lifetimes.

## Context usage

`session.context_breakdown` accepts a `session_id` and an optional matching `profile`. The session must belong to this server’s API registry and the approved workspace. Reading the report does not subscribe the caller, start a model request or change the chat.

The owner estimates the current prompt, allowed tools and active history. Compaction replaces earlier messages with the saved summary in this estimate. A queued prompt and a partial response are excluded until committed. Chat-only sessions count no tools. The report excludes prompt content, model names, file paths and credentials.

The main-branch response contains `categories`, `estimated_total`, `context_max`, `context_used`, `context_percent`, `context_estimated`, `context_source` and an empty `model` string. The meter stops at 100 percent while the estimate retains any excess.

The server advertises `dotnet-session-context-budget-v1` in `runtime.describe`. Clients can request `context_budget: true` in `client.capabilities` to receive an additional `budget` object. It reports the output reserve, input limit, remaining headroom, automatic compaction threshold, tool and message counts, and whether the system prompt is provisional. The [C# client](../Hermes.Gateway/README.md#inspecting-a-chats-context) negotiates this on each new connection.

## Steering and queued prompts

Use `session.steer` to send plain text to the current execution generation. A `queued` response reserves space in the running turn. The agent saves corrections between model requests, after any outstanding batch of tool results. If a response has already arrived, the agent can start a further model request within this turn. This can incur extra provider charges. During final wrap-up the inbox closes. A rejection with `delivered: false` confirms that no correction entered the turn. Keep a draft until its submission ID appears on a saved user message.

Use `prompt.submit` for a separate, ordered turn. Each session holds up to twelve queued turns. `session.info` events and `session.resume` snapshots include `pending` and `queue_held`. Follow each pending row’s advertised `controls`.

**The profile’s private `api-sessions.db` saves each waiting prompt and its images in the same transaction as its receipt.** Reopening a saved queue requires explicit release, prioritization or cancellation. A new submission returns `queue_held` until that decision is made. Retrying a previous submission with identical content and the original ID returns its receipt. The server clears its saved payload after a transcript commit, cancellation, replacement, terminal result or chat deletion. A transfer with uncertain delivery is excluded from recovery. Across all sessions the owner limits outstanding input to 64 MiB of encoded payload and 3,072 waiting rows, including holds in unopened chats. A session’s encoded pending text is limited to 1,600,000 bytes so a reconnect snapshot fits on the wire.

| Request | Effect |
| --- | --- |
| `prompt.submit` | Append a turn. An optional `interrupt_admission_id` stops that admission only if it is still running after the new input is accepted. Failed requests and duplicate retries never interrupt a successor. |
| `prompt.steer_queued` | Offer plain text at the next model request boundary. The row reads `started` with `steering` set until the turn settles. If the agent reaches a final answer before reading the text, the row returns to its original queue position. |
| `prompt.replace_queued` | Retire the old admission and append a replacement in one transaction. Retry only with the same original admission, new submission ID and content. An edit leaves a held queue paused. |
| `prompt.send_queued_next` | Prioritize a waiting turn, including its attachments. Release a hold and interrupt the current turn. Repeating this request for a started turn leaves it running. |
| `prompt.cancel` | Cancel a queued turn or withdraw a transfer before the agent begins saving it. A committed transfer stays in the transcript. |
| `session.interrupt` | Stop the requested execution generation. Supply `hold_queue: true` to pause queued turns. |
| `prompt.resume_queue` | Release a hold. A new submission also releases a manual hold in the current live session. |

Failed admissions roll back completely, including edits to queued entries. Upload image bytes again when retrying because staging handles are single use.

Use `prompt.receipt` to confirm delivery. A transfer that received a response and finished successfully settles as `steered`. An interrupted transfer that reached the transcript will never run again as a separate turn. Its `steer_evidence` reports `consumed` if an assistant response followed it, `needs_confirmation` if that response never arrived, or `unknown` when the result could not be established. Check tool effects independently. A graceful shutdown parks all remaining queued turns after its workers finish.

## Optional local groups

**Shared room text goes to each selected member’s configured provider and can incur separate charges.** Group chats are disabled until an operator explicitly selects two to six existing profiles under the same root.

```sh
hermes-dotnet serve --group-profiles alpha,beta
```

The operator must configure each member’s saved provider and model first. The server reads provider settings at launch and stores room history in the API owner’s private registry. Changing the allowed profiles, provider endpoints or models selects a separate room collection. Each member receives recent public room text. Personal histories, profile instructions, memory, skills, credentials belonging to other members and workspace tools stay outside the discussion.

The host processes requests in order. Each request gets one pass through the room roster. Use a member’s `@handle` to choose who answers this request. A message without a recognized handle, or with `@all` or `@everyone`, invites everyone. **Mentions choose responders only.** Future room turns can include earlier text as context for any member.

The native implementation exposes `groups.capabilities`, `groups.list`, `groups.create`, `groups.state`, `groups.log`, `groups.send`, `groups.stop` and `groups.disband`. Stop cancels queued and active room work. A provider may already have processed a request. Disband permanently retires the room ID while retaining its private history. On restart the owner marks interrupted room submissions cancelled and makes no automatic provider calls. Peer gateways, file sharing and automatic multi-round deliberation are outside this local mode.

## Embedding

Call `SessionServerEndpoints.MapSessionServer` on a loopback-only Kestrel app after attaching the HTTP authentication middleware. The grant handler requires an authenticated principal or the verified bearer middleware marker used by `Hermes.Server`. WebSocket upgrades use their own single-use grant. Dispose the asynchronous session owner before the registry and agent host.

```csharp
using var registry = new ApiSessionRegistry(host);
await using var sessions = SessionServerEndpoints.MapSessionServer(app, host, registry);
await app.RunAsync();
```

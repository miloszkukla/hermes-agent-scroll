# Agent-to-Agent connections

Hermes supports opt-in text exchanges with operator-configured A2A peers. Outbound tools and the inbound listener are independent. Both start disabled. An approved message goes to each selected peer and can reach that peer’s model provider. Inbound requests use your server profile’s provider. These calls may incur charges.

## Send to a peer

In the desktop app, open **Settings → Connections → Peer agents (A2A)**. You can also edit `a2a.json` in the active profile home. A saved configuration takes effect on the next interactive turn. Choose **Ask** access and enable **Peer agents** under **Settings → Tools**.

For a second native Hermes server listening locally on port 8642, use the following configuration.

```json
{
  "peers": [
    {
      "name": "researcher",
      "url": "http://127.0.0.1:8642/a2a",
      "tokenVariable": "RESEARCH_PEER_TOKEN",
      "capabilities": ["research", "review"],
      "timeoutSeconds": 120
    }
  ]
}
```

Set `RESEARCH_PEER_TOKEN` in the client process environment using your secret manager. Its value must be the credential assigned to this caller by the remote operator. Use distinct variables and values for different peers. Leave out `tokenVariable` only for an endpoint that accepts unauthenticated calls. Keep credentials out of configuration files, URLs and prompts. If a configured secret is missing, reused or invalid, Hermes disables the peer tools for that turn.

Use HTTPS outside loopback. Supply the peer base URL, including its path prefix. Hermes checks `/.well-known/agent-card.json` under that prefix and tries `/.well-known/agent.json` only on a 404. The advertised JSON-RPC endpoint must match the configured address. A separate `rpcUrl` is permitted on the same origin when the peer uses a distinct RPC path. Configure `tenant` explicitly when its card names a tenant. The client refuses redirects, card-selected address changes and tenant changes. It disables cookies and automatic proxy routing.

Each tool asks for approval. For network requests, review every destination, the bearer variable name and any text being sent. Hermes redacts recognized credentials and known secret values before displaying and transmitting the text. Review the content yourself for sensitive data. Treat peer responses as untrusted.

| Tool | Purpose |
| --- | --- |
| `a2a_list` | List the configured peers, capabilities, recent context IDs and exchange counts for this chat. |
| `a2a_discover` | Inspect an Agent Card by peer name or an exact configured URL. |
| `a2a_call` | Send a text task by peer name. Include the previous `context_id` to continue a conversation. |
| `a2a_history` | Read up to 200 messages for a context from this chat. The default is 50. |
| `a2a_orchestrate` | Match an operator-defined capability, or `*` for all peers. Up to six calls run concurrently. |

For fan-out, `all` returns the replies together. `first` returns the first successful result and stops waiting for other calls. Already contacted peers may keep working. `best` selects the longest successful reply, which is only a length comparison. Each recipient gets its own fresh context.

Tool results are limited to 24,000 serialized characters. A shortened result has `truncated` set to `true`. A single reply keeps its `context_id` for follow-up messages. Large lists and histories return a preview.

The client polls `GetTask` when a peer accepts work asynchronously. It never automatically sends the original message twice. A record marked `unconfirmed`, `TASK_STATE_SUBMITTED` or `TASK_STATE_WORKING` can represent work still running remotely. Check the recipient before repeating the request. Continue confirmed completed or clarification turns with their existing context IDs.

## Receive from a peer

Choose a dedicated API profile, configure its model, and follow the [local server setup](Server.md) for `API_SERVER_KEY`. Save an inbound file outside any approved workspace, such as `callers.json`. This file has a different purpose and format from the outbound `a2a.json`.

```json
{
  "name": "Research assistant",
  "callers": [
    { "name": "desktop", "tokenVariable": "DESKTOP_CALLER_TOKEN" }
  ],
  "maxTurns": 5,
  "rateLimit": 60,
  "timeoutSeconds": 120
}
```

Give each named caller its own random bearer of at least 24 printable ASCII characters without spaces or commas. Set `DESKTOP_CALLER_TOKEN` on the server to the same value as `RESEARCH_PEER_TOKEN` on the calling client. Use separate credentials for the general API, other peers, webhooks and model providers. The server checks for reused credentials at startup, including values assigned to different environment variables. Start the server with an explicit configuration file.

```sh
hermes-dotnet serve --port 8642 --a2a /absolute/path/to/callers.json
```

`gateway run` accepts the same option. Restart to apply caller changes. Omit `--a2a` to disable these routes. The listener binds to `127.0.0.1` and accepts direct loopback requests only. No public bind, browser or forwarded requests are supported. Peer credentials authorize only the A2A routes. The general API key cannot authenticate an A2A request.

| Request | Result |
| --- | --- |
| `GET /.well-known/agent-card.json` | Authenticated Agent Card advertising the text interface. The legacy `agent.json` path and both paths under `/a2a` also work. |
| `POST /a2a` | A2A 1.0 JSON-RPC using `Content-Type: application/json` and `Authorization: Bearer` with the caller’s token. |

Send a unique `messageId` for every new message. For example, the following request opens a conversation.

```json
{
  "jsonrpc": "2.0",
  "id": 1,
  "method": "SendMessage",
  "params": {
    "message": {
      "messageId": "client-message-001",
      "role": "ROLE_USER",
      "parts": [{ "text": "Summarize why eclipses occur." }]
    }
  }
}
```

Read the reply from `result.task.artifacts` and save `result.task.contextId` for follow-up messages. Use a new `messageId` and the same `contextId` within `params.message`. Identifiers use up to 64 ASCII letters, digits, hyphens or underscores. If a reply is lost, resend the identical message with the same ID and original context field. The server returns the original task across reconnects and restarts. Reusing an ID with different content or a different context is rejected.

| A2A method | Legacy alias | Behavior |
| --- | --- | --- |
| `SendMessage` | `message/send` | Wait for a response or set `params.configuration.returnImmediately` to receive the task immediately. |
| `SendStreamingMessage` | `message/stream` | Stream JSON-RPC task, artifact and status events over SSE. |
| `GetTask` | `tasks/get` | Retrieve the caller’s task by `id`. |
| `ListTasks` | `tasks/list` | Page through the caller’s tasks using `pageSize` and `pageToken`. Filter by `contextId` or `status`. |
| `CancelTask` | `tasks/cancel` | Cancel a running task by `id`. A late model reply cannot overwrite its canceled state. |
| `SubscribeToTask` | `tasks/subscribe` | Observe a known task over SSE. |

Closing an HTTP connection leaves admitted work running. Use `CancelTask` to stop it. A response beginning with `[INPUT_REQUIRED]` becomes a clarification request. Send the clarification in the same context. Provider failures expose a failed task without private error text. After an interrupted server process, unfinished tasks become failed and never restart automatically.

## Isolation and limits

The credential determines the caller. A2A uses dedicated SQLite files under the profile’s `a2a` directory. Peer input is framed as untrusted text. Slash commands, file references and other instructions remain text. Incoming turns have no tools, workspace access, personal memory, skills or native conversation history. The caller’s own prior exchanges with this model can be sent as conversational context. Use a new caller name when transferring access to someone else. Rotating a bearer for the same caller name preserves that caller’s history.

The server allows 1–32 named callers, up to eight active tasks globally and two per caller, with one active turn per context. `maxTurns` accepts 1–20 turns per context. `rateLimit` accepts 1–300 requests per caller per minute. Timeouts accept 1–300 seconds. A request can contain up to 16 text parts totaling 16,000 characters within a 64 KiB JSON body.

The server retains up to 1,024 tasks per caller and 4,096 per profile. It refuses new tasks when full to preserve duplicate detection. Outbound storage retains the most recent 2,048 exchange attempts per profile. A saved peer conversation belongs to the originating local chat and configured endpoint. Protect the profile directory and any backups as private conversations.

This implementation covers text messages, task queries, cancellation and server-sent events. It does not expose a live desktop session, accept file parts, send push callbacks, verify signed Agent Cards or offer multi-profile routing. Choose trusted peers and pin their endpoints in configuration.

Run the isolated tests from the solution root with the .NET 11 SDK.

```sh
dotnet test tests/Hermes.A2A.Tests
dotnet test tests/Hermes.Server.Tests --filter FullyQualifiedName~A2aRouteTests
```

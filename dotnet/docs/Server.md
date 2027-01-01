# Local HTTP and WebSocket API

Hermes can run a local API for an OpenAI-compatible client, a native gateway client or a script. The CLI starts one Kestrel listener on `127.0.0.1:8642` and uses the isolated `api` profile by default. It runs the model selected for that profile. A hosted model still receives the prompts you submit.

## Start the server

Use the .NET 11 SDK from the repository root. For a framework-dependent published CLI, install the .NET 11 ASP.NET Core runtime. In this example, replace `your-installed-model` with a model your local Ollama server already serves. Set `API_SERVER_KEY` to a long random token from a password manager in both the server shell and the client shell. Keep it separate from the model provider's key.

```bash
read -rsp 'Local API key ' API_SERVER_KEY
export API_SERVER_KEY
dotnet run --project src/Hermes.Cli -- serve --provider ollama --model your-installed-model
```

The model and provider overrides above apply to this launch. To save the model choice, run `dotnet run --project src/Hermes.Cli -- --profile api setup --provider ollama --model your-installed-model` once. Later launches can use `dotnet run --project src/Hermes.Cli -- serve`. The command `gateway run` starts the same service. Use `--port 8643` to choose another port. Ctrl+C stops the listener and drains active work.

In the second shell, load the same key and try a streaming request. The shell function supplies the header over standard input so the token stays out of command-line arguments.

```bash
read -rsp 'Local API key ' API_SERVER_KEY
export API_SERVER_KEY
hermes_local_api() {
  printf 'Authorization: Bearer %s\n' "$API_SERVER_KEY" | curl --silent --show-error --header @- "$@"
}
curl --silent --show-error http://127.0.0.1:8642/health
hermes_local_api http://127.0.0.1:8642/v1/models
hermes_local_api -N -i http://127.0.0.1:8642/v1/chat/completions \
  -H 'Content-Type: application/json' \
  --data '{"model":"hermes-agent","messages":[{"role":"user","content":"Write a two-line greeting."}],"stream":true}'
```

For a compatible client, set the API base URL to `http://127.0.0.1:8642/v1`, model to `hermes-agent` and API key to the local bearer token.

## Access and boundaries

- `GET /health` and `GET /v1/health` are public liveness checks. API routes require `Authorization: Bearer <API_SERVER_KEY>`. The WebSocket upgrade verifies a one-use ticket. Optional [incoming webhooks](Webhooks.md) use a dedicated route secret on `POST /webhooks/{route}`. Query parameters cannot authorize requests.
- This is a local service for a single trust domain. Everyone holding the key can use the configured model and manage this profile's API sessions, runs and jobs. Rotating the key preserves the profile's data. Do not expose the port through a tunnel, proxy or public network. The server ignores external listen settings and rejects cross-origin requests.
- The service takes an exclusive lease on its API session registry. Use separate profiles and ports for independent services. The registry admits API-created chats only. Personal conversations and workspace-linked sessions are unavailable through HTTP even if the same profile was selected. A local desktop or CLI user with profile access can still inspect the native history.
- HTTP turns and API jobs run in chat-only mode. The service omits profile instructions, custom identity, project files, memory, skills and MCP tools from the model context. It never lets a request select credentials, a different endpoint, a workspace or client-defined tools. The optional `serve --workspace DIR` grants workspace access only to matching WebSocket sessions with the native approval flow.
- `GET /health/detailed` reports model configuration, active HTTP turns and scheduler health. `GET /v1/capabilities` lists supported routes. `GET /v1/models` and `GET /api/model/options` advertise one virtual model. `GET /v1/skills` lists bundled skill descriptions. `GET /v1/toolsets` returns the empty HTTP tool inventory.

## Turn contracts

All JSON request bodies use `Content-Type: application/json`. The server accepts one completion per request. Supply text or a user content array with `text` and `image_url` parts. Responses input also accepts `input_text` and `input_image`. Image data must be inline base64 PNG, JPEG, GIF or WebP with the appropriate data URL prefix. Enable vision on the profile first. The server rejects network URLs and file paths.

| Route | Request and result |
| --- | --- |
| `POST /v1/chat/completions` | Supply `messages` ending in a user message. Initial system or developer instructions come first. The result is a Chat Completion with token usage. With `stream: true`, read SSE chunks through `data: [DONE]`. |
| `POST /v1/responses` | Supply `input` as text or a message array and optional `instructions`. For a follow-up, pass `previous_response_id` to branch at the saved assistant message. This preserves that point even if the original chat advanced. Streaming uses typed `response.*` events. |
| `GET` or `DELETE /v1/responses/{id}` | Retrieve or remove a stored response. `store: false` disables the response receipt. Native conversation history is still recorded and can be removed via the sessions API. |
| `POST /v1/runs` | Submit `input` and optional `session_id`, `previous_response_id`, `instructions` or initial `conversation_history`. HTTP 202 returns `run_id` and `session_id`. Execution continues after the client disconnects. |
| `GET /v1/runs/{id}` | Poll status, output, usage and any public error. Terminal states are `completed`, `failed` and `cancelled`. |
| `GET /v1/runs/{id}/events` | Follow SSE events including `message.delta` and the terminal `run.*` event. Reconnect using the last received SSE `id` as `Last-Event-ID`. A completed stream with no remaining data returns HTTP 204. |
| `POST /v1/runs/{id}/stop` or `/cancel` | Request cancellation of a detached run. Poll for the final outcome. |

Responses include `X-Hermes-Session-Id`. Send that header on your next turn to continue a chat. Alternatively, start with `X-Hermes-Session-Key` to associate an application-defined name with a new chat. Use one continuity mechanism per request. Initial instructions and history belong on the first turn. Existing conversations accept the next user message or an exact replay of prior user and assistant text followed by the new message.

Use `Idempotency-Key` on turn submissions to join a running request or retrieve its saved result after a retry. The key is scoped to the endpoint family and any explicit session ID. Reusing the key with a different turn returns HTTP 409. Successful retries include `Idempotency-Replayed: true`. An interrupted admission is marked failed on restart and is never automatically resubmitted. Unkeyed foreground requests cancel on disconnect. A keyed request can continue in the background. Stored response, run and retry receipts are available for 24 hours. Conversations persist until deleted. The databases are local SQLite files without application-level encryption.

## Sessions

Chats served through the API are shared with clients that hold the bearer key. Local chat lists label them **API**. The desktop displays their messages read-only and offers **Continue privately**. From the CLI use `hermes-dotnet -p api sessions branch SESSION_ID` and resume the returned ID. The private branch includes the copied history and is outside the API registry. Locally created conversations are excluded even when the server uses the same profile.

For a desktop-owned listener use **Local API and webhooks** or `/api`. See [desktop setup](Webhooks.md#desktop-setup). Closing the panel keeps the listener running. Stop it with **API ON → Stop API** before changing connection settings.

| Route | Behavior |
| --- | --- |
| `GET /api/sessions` | List active chats. Use `archived=true` to list archived chats. Supports `limit` up to 200, `offset`, `title` and `source=api_server`. |
| `POST /api/sessions` | Create a server-assigned ID. Optional fields are `title`, `system_prompt` and `model`. Success returns HTTP 201 and a `session` object. |
| `GET`, `PATCH` or `DELETE /api/sessions/{id}` | Inspect a session, change `title`, `pinned` or `archived`, or delete it with its associated receipts. An active turn prevents archiving and deletion. |
| `POST /api/sessions/{id}/fork` | Copy history to a new session. Optionally supply `through_message_id` and `title`. |
| `POST /api/sessions/{id}/model` | Acknowledge the configured model using `{"provider":"hermes","model":"hermes-agent"}`. Other provider routes are unavailable. |
| `GET /api/sessions/{id}/messages` | Page through visible user and assistant messages using `order=oldest` or `latest`, `limit` up to 500 and `offset`. Use `include_compacted=true` for the original transcript and `inline_images=true` to include image bytes. |
| `GET /api/sessions/{id}/messages/{message_id}` | Fetch one historical message. Hidden instructions and internal reasoning stay out of transcripts. |
| `POST /api/sessions/{id}/chat` | Send `{"input":"Hello"}` or `{"message":"Hello"}` for a native completion. Use `/chat/stream` for named SSE events such as `assistant.delta`, `assistant.completed`, `run.completed` and `done`. The stream's `X-Hermes-Run-Id` can be polled through `GET /v1/runs/{id}`. |

## Scheduled jobs

The local service polls its dedicated `api-routines.db` while it runs. The desktop and CLI use the same scheduler implementation with a separate `routines.db`. Each attempt starts a new API chat. Only local delivery is available.

```bash
hermes_local_api http://127.0.0.1:8642/api/jobs \
  -H 'Content-Type: application/json' \
  --data '{"name":"Morning prompt","schedule":"weekdays at 9am","timezone":"Europe/Warsaw","prompt":"Suggest one writing exercise.","repeat":5}'
```

- `GET /api/jobs?include_disabled=true` includes paused and completed jobs. Create jobs with `POST /api/jobs`. Acceptable schedules include `in 30m`, `every 2h`, an ISO timestamp or a cron expression. Optional fields include `timezone`, `repeat`, `paused`, `catch_up` and the cron-specific `grace_minutes` and `jitter_seconds`. HTTP accepts a positive integer or null for `repeat`. See [Routines](Routines.md) for scheduling rules.
- `GET`, `PATCH` and `DELETE /api/jobs/{id}` manage one job. A patch can clear `timezone`, `repeat`, `catch_up`, `grace_minutes` and `jitter_seconds` with JSON null. Append `/pause`, `/resume`, `/run` or `/cancel` and POST to perform that action. Resume with `{"schedule":"in 30m"}` to rearm a one-shot.
- A manual run waits for completion and preserves a scheduled occurrence that is still in the future. An optional `{"prompt":"Include current risks"}` adds context for that run only, up to 5,000 characters. The resulting chat and output may include this context. Use `GET /api/jobs/{id}/history` for local results.
- The scheduler claims due slots before invoking the agent. Claimed jobs wait for a free model slot if the service is busy. Interrupted scheduled attempts are recorded and paused for review. Outbound delivery, scripts and remote cron dispatch are unavailable. Signed webhook events create independent chat turns.

## Native gateway

`POST /api/gateway/attach` requires the HTTP bearer key and returns a loopback WebSocket URL and two subprotocol values. Connect to `GET /api/ws` using both returned subprotocols in order. The single-use grant expires in 30 seconds. Neither route accepts a browser Origin, proxy forwarding headers or query parameters. The native gateway client handles this handshake. Treat the attach response as a secret.

Group conversations are disabled by default. Launching with `serve --group-profiles alpha,beta` allows those named profiles to participate in native group rooms. Shared room text is sent to each selected member's configured model provider and can incur separate charges. Members share no personal profile history, memory or tools.

## Limits and checks

HTTP request bodies are capped at 36 MiB, message text at one million UTF-16 code units, and attachments at five images of at most 5 MiB each. Up to four HTTP model turns can run concurrently, including scheduled jobs. A busy session returns HTTP 409. A saturated host returns HTTP 429. Unsupported controls include external tool calls, live steering, cross-profile routing and approval callbacks over HTTP. The provider and generation settings come from the server profile.

Run the server integration and scheduler tests without provider credentials. They exercise Kestrel on ephemeral loopback ports, isolated profiles, fake model providers and disposable databases.

```bash
dotnet test tests/Hermes.Server.Tests/Hermes.Server.Tests.csproj -m:1
dotnet test tests/Hermes.Routines.Tests/Hermes.Routines.Tests.csproj -m:1
```

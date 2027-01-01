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

## Events, controls and reconnects

Callbacks run on a worker thread. In Avalonia, enqueue UI updates with `Dispatcher.UIThread.Post`. Keep callbacks short and avoid synchronous waits on the client.

| Event | How to handle it |
| --- | --- |
| `message.start` | `Text` holds the user text. `Payload.user_submission_id` identifies an optimistic message when available. |
| `message.delta` | Append `Text` to the current streaming segment. |
| `message.interim` | Seal the segment before tool activity. |
| `tool.start`, `tool.complete` | Use `Payload.tool_id` to associate the tool name with its result. |
| `approval.request`, `clarify.request` | Show the attached `GatewayPrompt` and pass that exact instance to `RespondAsync`. Only send an approval after a human decision. |
| `message.complete` | If `IsQueueSettlement`, retire only the indicated `ReceiptId`. Otherwise read `Payload.status` for `complete`, `interrupted` or `error`. Final text replaces the streamed segment. |
| `session.info` | When present, replace the queue from `Pending` and the hold state from `QueueHeld`. Each field can be absent on unrelated updates. |
| `session.snapshot` | Replace prior state with `Snapshot`. Rebuild any pending question UI from this snapshot. |
| `session.unavailable` | The gateway can no longer resume this session. Keep other chats active. |

Use `ListAsync` for live and stored sessions. `RenameAsync`, `ArchiveAsync` and `BranchAsync` use the last observed revision. `InterruptAsync` targets the current execution generation. `RequestAsync` provides access to additional methods offered by the connected owner.

A `GatewayReceipt` separates your submission ID from the server’s admission ID. If the transport loses a submission acknowledgement, `GatewaySubmissionException` retains the submission ID for reconciliation. Reconnect restores mounted chats and replays missing events without resubmitting input. Keep stable IDs in the caller if recovery must span application restarts. Confirm the result before explicitly retrying a submission or mutation.

## Steering and the queue

`SteerAsync` targets the current execution generation. A `queued` reply means the owner accepted an in-memory correction. Keep the draft until its `submission_id` is confirmed by `message.start` or `GatewaySnapshot.SubmissionIds`. The latter maps saved user row sequences to their submission IDs when the owner supplied them. Two corrections can have identical words. A `rejected` reply with `delivered: false` confirms non-delivery. A rejection without that flag or a lost acknowledgement leaves delivery uncertain.

For an independent turn, call `SubmitAsync` while the session is busy. To stop the current admission after the owner accepts the new one, call `SubmitInterruptingAsync` with its receipt. Use `pending.AsReceipt(snapshot.Id)` to control a queued input after a reconnect. Only offer the actions listed in `pending.Controls`. The `steer`, `replace` and `send_next` actions map to `SteerQueuedAsync`, `ReplaceQueuedAsync` and `SendQueuedNextAsync`. Stop with `InterruptAsync(id, holdQueue: true)` to park the queue. Call `ResumeQueueAsync` to continue.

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

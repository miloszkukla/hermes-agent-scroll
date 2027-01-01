# Incoming webhooks

A local process can submit a signed event to `POST /webhooks/{route}`. Hermes verifies the request, checks the event type, renders a configured prompt and starts one chat-only turn in a fresh API session. **Accepted events can incur model charges.** The sender receives a receipt. The operator can inspect the resulting chat through the authenticated [session API](Server.md).

The feature is off by default. It runs on the existing IPv4 loopback listener. A hosted webhook service cannot reach this listener directly. Keep the listener private. Use a trusted local event producer and avoid exposing the API through a public proxy or tunnel.

## Desktop setup

1. Switch to a local agent and select its model. Give the desktop process access to `API_SERVER_KEY` and a separate signing variable for each route. If you set them in a shell, launch the desktop from that shell. Enter only the variable **names** in the editor.
2. Open **Local API and webhooks** from the command palette or type `/webhooks`. Choose **Edit endpoint** to change the loopback port or the API bearer variable. The default port is 8642. Port 0 lets the operating system choose a free port.
3. Choose **Add route**. For example, enter `build`, the `generic` signature, `BUILD_HOOK_SECRET`, the event `build.finished` and the prompt `Summarize build {build.id} for {repository.name}.`
4. Choose **Preview sample** to test a JSON example locally. The preview checks the event filter and renders the prompt even when the route is disabled. It does not authenticate a signature, send the event, call the provider, start a listener or save the sample.
5. Select **Enable when the API starts** and choose **Save route**. You can also enable a saved route later.
6. Choose **Review start**. Check the current agent, model and existing API jobs before choosing **Start API**. **Starting the API can run due HTTP jobs and incur provider charges.** Use **Copy webhook URL** to get the actual address.

```json
{
  "type": "build.finished",
  "repository": { "name": "demo" },
  "build": { "id": 17, "status": "passed" }
}
```

The sample renders `Summarize build 17 for demo.` GitHub and GitLab can supply the event name through their respective headers. Other signature families take the event name from the payload. A filtered event produces no prompt. Preview shows the rendered input, so use synthetic data.

The server stays off when the app launches. An enabled route can receive signed events only while the listener is running. Closing the panel leaves the server running. Use **API ON** in the status bar to return to the panel, then choose **Stop API** before editing, disabling or deleting a route, switching profiles, connecting to a gateway, or changing provider settings. Stopping cancels active API turns and the HTTP scheduler. It preserves saved routes, duplicate receipts, jobs and conversations. Start the server explicitly after a restart.

Desktop settings live in `profiles/NAME/desktop-api.json` under the native data root. A private profile lock prevents a second desktop editor from changing the configuration while it is being served. The file holds the port, environment variable names and up to 64 route definitions. Disabled routes do not need a configured signing secret. Keep credentials and sensitive payloads out of templates and event labels. Changes made outside the editor must be reloaded before saving or starting.

The desktop listener uses the current native agent's provider with the same bearer authentication, isolated API chats and [HTTP job store](Server.md) as the CLI server. Its loopback address is fixed to `127.0.0.1`. The desktop does not grant API sessions a workspace or enable group profiles or A2A peers. The provider, API and active webhook routes must use distinct credentials. The app checks both variable names and resolved values, including temporary provider keys.

## CLI setup

1. Configure the `api` profile and `API_SERVER_KEY` as shown in [Start the server](Server.md#start-the-server).
2. Save this JSON as `hooks.json` in a private operator directory outside the project workspace. Put only environment variable names in the file. The server rejects linked paths, configuration inside the approved workspace, unknown fields, missing keys and reused secrets.
3. Give the server and the local sender a dedicated random `BUILD_HOOK_SECRET`. Keep the API bearer token on the operator side.

```json
{
  "routes": {
    "build": {
      "signature": "generic",
      "secretEnv": "BUILD_HOOK_SECRET",
      "events": ["build.finished"],
      "prompt": "Summarize build {build.id} for {repository.name}. The result was {build.status}.",
      "rateLimit": 30,
      "maxBodyBytes": 65536,
      "timeoutSeconds": 60
    }
  }
}
```

From the repository root in Bash, load the signing secret and start the listener. Replace the path with the location of your file.

```bash
read -rsp 'Build webhook key ' BUILD_HOOK_SECRET
export BUILD_HOOK_SECRET
dotnet run --project src/Hermes.Cli -- serve --webhooks /private/operator/hooks.json
```

The published CLI also accepts `hermes-dotnet gateway run --webhooks FILE`. Restart the service after editing the file or rotating keys. Omit the option to disable webhook handling. Authenticated `GET /v1/capabilities` reports `features.signed_webhooks`.

## Send the same event twice

Use a separate shell with only the signing key for this route. Save the following as `SendEvent.cs` outside a project directory and run `dotnet SendEvent.cs` with the .NET 11 SDK. For a different port, use `dotnet SendEvent.cs -- 8643`.

```csharp
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

var secret = Environment.GetEnvironmentVariable("BUILD_HOOK_SECRET")
    ?? throw new InvalidOperationException("Set BUILD_HOOK_SECRET first.");
var port = args.Length == 0 ? 8642 : int.Parse(args[0], CultureInfo.InvariantCulture);
var url = new Uri($"http://127.0.0.1:{port}/webhooks/build");
const string body = """
    {"type":"build.finished","repository":{"name":"demo"},"build":{"id":17,"status":"passed"}}
    """;
string stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
byte[] signed = Encoding.UTF8.GetBytes(stamp + "." + body);
byte[] mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed);

using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
for (int attempt = 0; attempt < 2; attempt++)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, url);
    request.Headers.Add("X-Webhook-Timestamp", stamp);
    request.Headers.Add("X-Webhook-Signature-V2", Convert.ToHexStringLower(mac));
    request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
    using var response = await client.SendAsync(request);
    Console.WriteLine($"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    response.EnsureSuccessStatusCode();
}
```

For a new delivery, expect `202 accepted`, followed by `200 duplicate`. Both responses have the same `delivery_id`. The requests share a timestamp and identical body bytes. Re-signing with a new timestamp creates a different generic delivery.

## Route settings

The CLI configuration file supports 1–64 routes in a JSON object up to 64 KiB. Its format is separate from the desktop settings file. The desktop can save an empty route list and enforces the same 64 KiB configuration limit. Route names are case-sensitive, start with an ASCII letter or digit, and contain up to 64 letters, digits, hyphens or underscores.

| Field | Behavior |
| --- | --- |
| `signature` | Required. Choose one scheme from the table below. |
| `secretEnv` | Required. A dedicated environment variable for this route. |
| `events` | Up to 128 exact event names. An empty or omitted list accepts every event. |
| `prompt` | Optional template, up to 4,096 characters. The default includes the route, event and full payload. |
| `rateLimit` | Authenticated attempts per rolling minute, from 1 to 300. Defaults to 30. |
| `maxBodyBytes` | Raw body limit, from 1 to 1,048,576 bytes. Defaults to 1 MiB. |
| `timeoutSeconds` | Cooperative turn deadline, from 1 to 300 seconds. Defaults to 60. |

Send an uncompressed UTF-8 JSON object or URL-encoded form with unique keys. Nested JSON fields use dot notation, such as `{repository.name}`. The placeholders `{event_type}` and `{__raw__}` supply the event name and parsed payload. Missing fields remain literal. Substitution runs once. Only the rendered prompt goes into the user message, so select fields carefully if payloads contain sensitive data. The prompt must fit 16,384 UTF-16 code units.

GitHub and GitLab routes use their respective `X-GitHub-Event` or `X-GitLab-Event` header first. Otherwise Hermes reads `event_type`, then `type`, then defaults to `unknown`. Treat event headers as routing hints. These headers are outside the signature.

## Signature schemes

HMAC inputs use the exact body bytes on the wire. The dot in each expression is a literal ASCII period. Use HMAC-SHA256 with the UTF-8 signing secret. Hex signatures are lowercase. Timestamps are decimal Unix seconds within five minutes of the listener clock.

| Scheme | Headers and signed content | Duplicate identity |
| --- | --- | --- |
| `generic` | `X-Webhook-Timestamp` and `X-Webhook-Signature-V2` with the hex MAC of `timestamp.body` | SHA-256 of `timestamp.body` |
| `github` | `X-Hub-Signature-256` with `sha256=` followed by the hex MAC of the body | SHA-256 of body |
| `linear` | `Linear-Signature` with the hex MAC of the body | SHA-256 of body |
| `gitlab` | `X-Gitlab-Token` with the shared token | SHA-256 of body |
| `standard` | `webhook-id`, `webhook-timestamp` and `webhook-signature` with `v1,` followed by the base64 MAC of `id.timestamp.body` | Signed message ID |
| `svix` | The same format with `svix-id`, `svix-timestamp` and `svix-signature` | Signed message ID |

Standard and Svix support a space-separated list of signatures during key rotation. A `whsec_` secret in those schemes contains a base64-encoded key after the prefix. GitLab's token mode sends a reusable secret and has no body signature. Prefer `standard` for compatible signing-token senders. Generic V1, mixed signature families, insecure mode and query credentials are rejected. An API bearer cannot authorize a webhook and a route secret cannot authorize an API request.

## Receipts and limits

- Hermes commits the receipt and turn together in the selected profile's `api-turns.db` before dispatch. The receipt is scoped to the profile, route and authenticated delivery identity. It survives listener restarts, chat deletion and changes to unsigned delivery headers.
- Receipts expire after 24 hours. Body-only schemes have no timestamp check, so the same signed body can be accepted again after expiry. Two intentional identical body-only events within the window count as one. Include a distinct event identifier in the signed body when needed.
- `202 accepted` confirms admission. A disconnect does not cancel an admitted turn. An interrupted, failed or timed-out turn retains its receipt to prevent accidental repeats. `200 duplicate` acknowledges a retry and `200 ignored` indicates an event filter mismatch.
- With webhook handling enabled, missing routes and invalid signatures return 404. If all routes are disabled, the path falls under ordinary API bearer authentication. Malformed input returns 400, an unsupported media type returns 415 and content exceeding the configured limits returns 413. The body read deadline is 15 seconds. Authenticated attempts over the route limit return 429.
- At most two webhook turns can occupy the four HTTP model slots. If admission is unavailable, the service returns 503 before starting a turn. Retry with the same signed event while its timestamp remains fresh. Respect `Retry-After` on 429 and 503.
- The API profile supplies the model and generation limits. Payloads cannot select a session, credentials, endpoint, profile, workspace or tools. The server omits private profile instructions, memory and project files. Each accepted turn gets an independent API-owned chat even when the WebSocket server has workspace access.

This implementation handles local incoming events only. There are no script hooks, remote cron triggers, batch delivery, outbound replies or cross-profile routes. To run the offline editor, lifecycle and signature tests, use `dotnet test tests/Hermes.Server.Tests/Hermes.Server.Tests.csproj -m:1 --filter "FullyQualifiedName~Webhook|FullyQualifiedName~DesktopApi"`.

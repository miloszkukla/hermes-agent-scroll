# Sign in to Nous Portal

The native Hermes agent can use a Nous account for model discovery and Chat Completions. Approval grants `inference:invoke` for one running app or CLI process. The sign-in flow requests no billing management, cloud administration or API key management privileges. You can explicitly [check the signed-in account’s balance and plan](Billing.md). Model requests send the conversation, including any tool results or attachments in context, to Nous. Your provider may charge for those requests.

## Desktop

1. In **Settings → Model**, select **Nous** under **Provider**. Choose **Sign in to Nous Portal**.
2. Select **Open verification page** or navigate to [Nous Portal](https://portal.nousresearch.com/device) on your own device. Enter the code shown in Hermes before its deadline. Only approve a sign-in you started. Keep the code private.
3. After approval, choose **Load models**, select a model, and save the settings. Signing in selects the Nous endpoint and clears the key fields in the form. A supplied API key takes precedence if you configure one.

The app opens a browser only when you choose the button. **Cancel** stops polling. **Sign out** clears the local grant. The model and endpoint can remain in your profile after you close Hermes. Sign in again when you next open the app.

## Terminal

Use an interactive terminal. The [CLI guide](CLI.md) covers running `hermes-dotnet` from source or a published build.

```sh
hermes-dotnet models --portal
hermes-dotnet chat --portal --model MODEL_ID
hermes-dotnet ask "Explain this project." --portal --model MODEL_ID
```

Replace `MODEL_ID` with an available Nous model. Each command requests a new code. Open the displayed Nous address, enter that code, and approve the request. Press Ctrl+C to cancel. A single interactive `chat` keeps the same sign-in across turns.

`--portal` temporarily selects Nous and bypasses API key settings for that invocation. Use it with `chat`, `ask`, or `models`. The flag cannot be combined with gateway mode or provider, protocol, key variable or base URL overrides. A profile already configured for Nous can supply the model ID.

## Credential lifetime and recovery

Hermes keeps device, access and refresh credentials in process memory. The native flow neither reads nor writes Python Hermes credential stores. It does not put tokens in profile settings, conversations, environment variables or command output. Signing out, starting another sign-in or disposing the agent clears the local session. Local sign-out does not revoke a remote account or recall data already sent to a model.

| What happened | What to do |
| --- | --- |
| The code expired, or you declined approval | Start sign-in again to request a new code. |
| The service is busy | Wait and retry. The client already backs off while waiting for device approval. |
| Refresh failed after the request was sent, or the new token was rejected | Sign in again. The old refresh token may already be spent. |
| The verification link or granted scope is invalid | Stop the attempt. Confirm that you are using the official Nous Portal. |

## Protocol and tests

The client uses `hermes-cli` and form-encoded requests against `https://portal.nousresearch.com`. It accepts a verification link only for the matching user code at `/device`. The private device code travels only to the token endpoint.

| Method and path | Purpose |
| --- | --- |
| `POST /api/oauth/device/code` | Request inference-only approval. |
| `POST /api/oauth/token` | Poll for approval, or rotate a token with the refresh secret in the `x-nous-refresh-token` header. |
| `GET /api/billing/state` | Read the balance and spending settings on request. |
| `GET /api/billing/subscription` | Read the current subscription on request. |
| `GET https://inference-api.nousresearch.com/v1/models` | List models. |
| `POST https://inference-api.nousresearch.com/v1/chat/completions` | Request a model response, including streaming. |

The client disables redirects, cookies and proxy routing. It ignores alternate inference URLs in token responses. Only the two inference routes and explicit Portal billing reads above receive a bearer. The handler builds a separate request so that the caller's request and client defaults never carry the bearer. Nous validates the token. Hermes reads the returned scope and lifetime to decide whether to use or refresh it.

The inference client refreshes on demand when two minutes or less remain. Concurrent callers share a single rotation. Canceling a caller stops its wait. An already issued rotation can finish so another caller never has to reuse a spent token. Sign-out cancels outstanding exchanges. A model HTTP 401 allows one refresh and retry. The sign-in handler does not replay a model request after losing its connection. Billing reads never initiate a refresh or retry.

Run the offline tests from the solution directory with the .NET 11 SDK.

```sh
dotnet test tests/Hermes.Portal.Tests -c Release
```

The tests use simulated HTTP handlers, synthetic credentials and a controllable clock. They make no live sign-in or inference requests.

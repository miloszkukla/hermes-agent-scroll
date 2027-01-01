# Fallback models

A fallback is an alternate inference endpoint or model that Hermes can offer when a chat request cannot begin. The feature starts off. **A switch sends the active conversation to the approved provider.** Instructions, recent history, tool definitions and results, images and other attachments can be included. Confirm that each provider is appropriate for the data in the conversation.

## Desktop

1. Open **Settings → Model → Fallback models**.
2. Select **Add fallback**. Choose a provider or enter an endpoint, select the API protocol, enter the exact model ID and supply the name of its key variable if authentication is required. Changing the URL clears the key variable.
3. Add up to three routes. **Move up** changes the order. Choose **Apply**, then **Save changes** in Settings. Remove all entries and save to turn the feature off.
4. If the primary request fails before a response begins, check the proposed model, URL and credential variable. Choose **Allow once** to use that route for the rest of the turn, or **Deny** to stop. A further switch needs a new approval.

## CLI

The following example assumes a primary provider is already configured and a separate local service is listening on port 1234. Replace `local-backup` with the ID of an installed model.

```sh
hermes-dotnet config set fallbacks '{"first":{"protocol":"ChatCompletions","baseUrl":"http://127.0.0.1:1234/v1","model":"local-backup"}}'
hermes-dotnet config get fallbacks --json
hermes-dotnet chat
hermes-dotnet config unset fallbacks
```

Additional routes use `second` and `third`, in that order. Each takes `protocol`, `baseUrl`, `model` and optional `keyVariable`. The supported protocols are `ChatCompletions`, `Responses` and `Anthropic`. Use an HTTPS URL for a remote provider. Keep credentials out of URLs and configuration values. Give each distinct endpoint its own credential.

Only local interactive chats offer a switch. A one-shot CLI invocation, an API or messaging request, a connected gateway, a scheduled job and an unattended run cannot switch providers this way. The model assigned to a subagent or a separate review stays in effect. Summarization also uses the original provider.

## What happens on failure

- The [provider runtime](../src/Hermes.Runtime/README.md) considers HTTP 429, 502, 503 and 504, a DNS failure or a refused connection. Eligible failures can follow a short retry on the original service.
- Authentication errors, malformed replies, timeouts, cancellations and interrupted successful responses end the request. The runtime treats successful HTTP headers as a response start, even when the stream has emitted no visible text.
- A configured key variable with no value makes that alternate route unavailable. Fallback providers do not inherit an in-memory key or a Nous device grant. A key shared across different route URLs also makes that alternate route unavailable.
- The selected alternate handles remaining generation calls for the current turn. Earlier completed tool calls and their results are retained. The next turn returns to the original route. Review actions already taken before retrying any interrupted work.
- Size the primary context and output limits to suit the alternate models as well. Choose alternates with the image and tool capabilities the conversation needs. The usage report records the model that reported each token count. Fees depend on the provider.

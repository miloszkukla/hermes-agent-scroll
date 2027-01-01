# Codex account

Hermes uses a separate Codex app-server sign-in for each Hermes profile. It does not import the regular Codex CLI session, environment credentials, API keys or browser cookies. Choose a trusted Codex executable. Review its path, digest, intended operation and network access before each launch.

## Sign in

On the Linux desktop, enter `/codex` in an idle private chat or use **Ctrl+K → Codex account and chat**. Enter the **Codex executable** path. Choose **Check status** or **Sign in**, then review the operation. **Start Codex chat** also requires a **Model ID** and another review.

In an [attended terminal](TerminalCodex.md), replace the example executable with its absolute path. Keep the same Hermes profile for every operation.

```sh
hermes-dotnet --profile research codex status --executable /absolute/path/to/codex
hermes-dotnet --profile research codex login --executable /absolute/path/to/codex
hermes-dotnet --profile research codex chat --executable /absolute/path/to/codex --model MODEL_ID
hermes-dotnet --profile research codex logout --executable /absolute/path/to/codex
```

1. Request sign-in yourself. Hermes asks the isolated app-server for ChatGPT device authorization only.
2. Open `https://auth.openai.com/codex/device` yourself in a trusted browser. Enter the short code shown in your own active sign-in prompt. Never share it, put it in a chat or follow a code someone else sent you. Hermes does not open or control a browser.
3. Finish the sign-in and return to Hermes. Wait for verification before starting a chat. If your organization disallows device authorization, this flow cannot sign in.

The current client accepts that exact URL and two groups of four uppercase ASCII letters or digits separated by one hyphen. This is a compatibility assumption based on the [Codex app-server device flow](https://developers.openai.com/codex/app-server/). A different format is rejected without displaying the challenge. Check the trusted executable’s compatibility before trying again.

## What Hermes verifies

The app-server manages its own credentials in the selected profile’s private Codex state. Hermes asks for account status with proactive refresh disabled. The account client never asks for tokens or opens authentication files. A successful device event must match the pending request and a fresh status read must confirm a ChatGPT user. Chat requires a verifiable user ID and the selected workspace ID when supplied. Hermes compares a process-local fingerprint. A changed identity invalidates the chat. The account display omits names, addresses, identifiers and plan information.

The client clears the temporary code field on every exit. Managed strings, screenshots and terminal history outside Hermes cannot be guaranteed to disappear. Cancelling an unfinished sign-in requests cancellation of that specific challenge when its identifier is available. If cancellation races sign-in or the server disconnects, use **Check status** before retrying.

If the server reports a signed-in account without an available user ID, Hermes explains that limitation. You can still sign out. A real login and model request have not been tested with this integration.

## Sign out

Choose **Sign out** or use the logout command above. Hermes asks the isolated app-server to sign out and verifies the result with another status read. An isolated ChatGPT session without a verifiable user ID can still be signed out explicitly. Close an active Codex chat first. Sign-out leaves your separate Codex CLI configuration and saved Hermes transcripts alone.

If verification fails, avoid posting server logs or sign-in material. Check the selected profile, the trusted executable and [device-code availability](https://developers.openai.com/codex/auth/). Hermes has no browser-login or API-key fallback for this feature.

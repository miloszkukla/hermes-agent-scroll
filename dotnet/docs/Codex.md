# Chat through Codex

Use an installed, trusted Codex executable for a **fresh text conversation** on Linux. Start in [Avalonia](DesktopCodex.md) with `/codex` or use the [interactive terminal](TerminalCodex.md). Pick a compatible model by its exact ID. You can leave your usual Hermes provider unconfigured or keep using it in other conversations.

| What you want | What to choose |
| --- | --- |
| Verify the executable offline | Use the [compatibility check](#check-compatibility-offline) below. |
| Check whether this profile is signed in | **Check status** or `codex status`. This starts the selected executable with network access. |
| Sign in | **Sign in** or `codex login`. Use the displayed device code in your own browser. |
| Start a conversation | **Start Codex chat** or `codex chat`. This opens a new thread with an empty history. |
| Leave the thread | End it in the desktop tab or type `/quit` at the terminal prompt. The sign-in stays in this profile. |
| Sign out | End the thread, then use **Sign out** or `codex logout` with the same Hermes profile. |

## Decide what to trust

Read the [launcher requirements](CodexProcess.md) first. Use a private, user-owned profile, a trusted static binary and the system installation of bubblewrap. Review the operation, profile, model, full executable path, SHA-256 digest and account state directory before every launch. Verify the publisher separately.

**An approved executable can access this profile’s Codex account and the host network, including local services.** Account limits or charges may apply. The model thread must acknowledge an empty, read-only working environment, no model tools, no inherited instructions and network access disabled in its sandbox. Those model restrictions do not block the executable’s own account and model traffic. A mismatched or incomplete acknowledgement ends startup.

Codex manages its own sign-in under the profile’s `codex-app-server/state`. Keep this directory private. It can contain credentials. The launcher omits the regular CLI home, host credentials, OS keychain, projects and shell environment. It allows one owner at a time. Hermes does not read tokens, copy a login from another application, open a browser, or send an API key to this runtime. Device-code sign-in depends on account and workspace policy. See [Codex authentication](https://developers.openai.com/codex/auth/) and [the account checks](CodexAccount.md).

## Know what stays on disk

Hermes stores the accepted question, the confirmed final answer and any reported token counts in the ordinary local conversation database. A thread stays open for follow-ups. Only fresh text goes to `turn/start`. No imported history, files, saved drafts, Hermes memory, skills or external tool requests go with it. An account change, a lost connection, cancellation during a turn or an ambiguous result ends the thread. Check the conversation before resending a question. It may have reached the service even if there is no recorded reply.

The saved conversation remains readable after the process ends. A new Codex chat starts empty. If you choose to continue the saved conversation through a different model, review that route and the history it may receive. Codex replies use a separate usage label. See [usage receipts](CodexUsage.md) for missing counts and interrupted turns. The final bill depends on the account.

## Check compatibility offline

With a .NET 11 SDK, run the following command from the solution directory. Supplying the path explicitly authorizes this **one offline launch** in a disposable profile. Use a binary whose provenance you have checked.

```sh
dotnet run --file scripts/CheckCodex.cs -c Release -- --executable /absolute/path/to/codex
```

The [probe](../scripts/CheckCodex.cs) starts the real executable in a new network namespace and checks initialization, signed-out status and the effective policy of a new ephemeral thread. It sends no prompt or device-code request. The .NET SDK may need to restore build dependencies before it runs. The probe checks local compatibility only. It cannot verify account eligibility, a particular model or a live response.

The reference check used Codex CLI 0.180.0 on Linux x64. No live account was used. A signed-in response must include a usable `userId`. If this field is absent, Hermes can sign out of that profile but cannot start a chat. This client depends on experimental fields, including confirmation of `isolatedDynamicTools`. Other versions may reject the request or omit a required field. See [Codex App Server](https://developers.openai.com/codex/app-server/), [the stdio checks](CodexWire.md) and [the accepted thread and turn events](CodexThread.md).

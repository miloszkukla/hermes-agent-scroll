# Check your Nous balance and plan

These are private, read-only views of the current [Nous Portal sign-in](Portal.md). They show values returned by Nous for that account. The model running in a chat can have a different provider. Local token and cost estimates stay separate.

## Desktop

In a private chat, use **Settings → Model → Sign in to Nous Portal** if you need to connect your account. Open the command center with **Ctrl+K**. Choose **View Nous billing** for the balance or **View Nous plan** for subscription details. The **Nous billing** and **Nous plan** panels each load only their own data. You can check the signed-in account while another chat provider is selected.

![Balance from a test account](images/nous-balance.png)

![Subscription details from a test account](images/nous-plan.png)

## Terminal

Start a private interactive chat with `hermes-dotnet chat --portal --model MODEL_ID`. Replace `MODEL_ID` with an available Nous model and complete the sign-in for that invocation. At the idle prompt, type one command.

| Command | What it shows |
| --- | --- |
| `/billing` | USD balance, monthly spending limit and spend so far, auto-reload status and any reported thresholds when enabled, and the Keep going on credits setting. |
| `/billing plan` | Current plan, monthly and remaining credits, cycle end, and any reported cancellation or scheduled downgrade. |

Both commands leave the draft, waiting messages and transcript alone. The result appears on your terminal, so consider who can see your screen or scrollback. Piped input, batch and one-shot prompts, connected chats, queue actions, steering and command replay cannot request these views. Type the command directly instead of using a bracketed paste.

## Read the result

- **unavailable** means the server omitted the field, its format was invalid or it fell outside the supported display values. Roles can affect what the server returns. A reported zero or an explicit off setting remains visible.
- **No current subscription** appears only for an explicit empty subscription. The supported plan labels are Free, Plus, Super and Ultra. The app hides other labels, account and organization names, identifiers, payment details, links and raw server errors.
- Balances are in USD. Subscription credits use the numbers reported by the plan. Hermes makes no conversion between them.
- A read requires a current, unexpired sign-in. A refresh token alone is insufficient. Signing out, replacing the sign-in, rotating its token or closing the app invalidates the view. Start a fresh sign-in if needed. A refusal leaves the inference sign-in alone.

## Access and limits

The [pinned Portal client](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/nous_billing.py) defines two overview reads with no additional permission. Hermes keeps the existing `inference:invoke` grant. Each explicit request sends one authenticated HTTPS GET to `portal.nousresearch.com`, either `/api/billing/state` or `/api/billing/subscription`. The client accepts up to 64 KiB of JSON and waits up to 15 seconds. It never follows redirects, starts sign-in, requests a broader grant, refreshes the token or retries during a billing read.

There are no purchases, top-ups, payment method controls, plan changes or remote spending approvals here. Those operations need separate authority. The views omit the upgrade catalog and usage gauges fetched by other upstream screens. Billing data stays out of chat messages, model requests and saved profile settings.

The offline transport and terminal tests use synthetic sign-ins. From the solution directory, run them with the .NET 11 SDK.

```sh
dotnet test tests/Hermes.Portal.Tests -c Release --filter FullyQualifiedName~Billing
dotnet test tests/Hermes.Cli.Tests -c Release --filter FullyQualifiedName~TerminalBilling
```

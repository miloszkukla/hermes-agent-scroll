# Schedule a routine in private terminal chat

Open `hermes-dotnet chat` and type `/blueprint` or `/bp` at the idle prompt. The terminal lists the available templates and explains which ones require unavailable services. Browsing and filling a form take place locally. Neither operation creates a routine or contacts a provider.

## Fill a template

Type `/bp custom-reminder` to answer one question per field. Each field shows its type, any choices and the default. Press Enter to keep a default, or type `/cancel` to leave the form. You can also supply fields directly.

```text
/bp custom-reminder what="Take a screen break" time=14:15 recurrence=weekdays deliver=local
```

This proposes a reminder at 14:15 each weekday in the displayed time zone. Use single or double quotes around values with spaces. Enter each field once. A field in quotes is ordinary text, so `what="Check {time}"` keeps the braces. With at least one field supplied, omitted fields use their valid defaults. A missing required value still needs an answer. See the [blueprint catalog](BlueprintCatalog.md) for the full list and choices.

The default `deliver=local` keeps results in this profile’s routine inbox. To send a report elsewhere, choose an exact configured report alias shown beside `deliver`. A private terminal has no messaging origin. Review the recipient, account and service before approving an external report. If the alias is unavailable, the request stops without substituting another destination.

**Check the full prompt, model, endpoint, schedule, upcoming dates and delivery.** Approving creates the displayed definition. Future runs may contact the provider and incur charges. Use `/cron` to see scheduled routines and `/inbox` to inspect reports. The creation command never starts a run. See [Routines](Routines.md) for scheduler operation.

## Review suggestions

`/suggestions` and `/suggest` show up to five pending suggestions for this profile.

| Command | Effect |
| --- | --- |
| `/suggest catalog` | Review four starter proposals. Approval adds eligible new proposals to the list without scheduling them. |
| `/suggest from-chat` | Review the evidence from an eligible completed private turn. Allow one tool-free provider evaluation. Review a proposed definition separately before storing it. |
| `/suggest accept 1` | Review and approve the selected routine before it is scheduled. |
| `/suggest dismiss 2` | Review the selected proposal before dismissing it. |
| `/suggest clear` | Review and remove accepted suggestion records only. Scheduled routines, pending suggestions and dismissals stay in place. |

Use a number from the displayed list, an exact suggestion ID or a unique full title. A number continues to refer to the displayed item even if another item disappears. Run `/suggest` again after changing chats or if another client decides an item. An unavailable suggestion can be dismissed. Accepting it requires the listed capabilities.

Clearing an acceptance record allows a similar suggestion to appear again. Check `/cron` before scheduling another copy. See [suggestion history and retention](RoutineSuggestions.md) for details.

`from-chat` is opt-in. It can propose a read-only report based on a supported file task in the selected workspace. Ordinary messages do not start an evaluation. Declining the first review keeps the excerpt local. Declining the second leaves the proposal unsaved. No evaluation can create a job.

## Input and consent

Type decisions individually. `--yes` never approves a review here. Enter declines an approval. A changed review requires a fresh decision. These controls leave existing drafts, attachments and queued prompts in place.

Standalone commands are refused on connected gateways, during an active reply, through queued or redirected input and in a dedicated GGUF chat. The interactive editor treats bracketed pastes as message text and rejects pasted decisions. Terminals without bracketed paste cannot distinguish typing from pasted keystrokes. Do not paste commands or approval answers into those terminals. For literal examples in chat, include them in a sentence or review the full message with [`/compose`](TerminalComposer.md).

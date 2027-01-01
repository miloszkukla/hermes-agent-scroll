# Review proposed memory and skill changes

Use an idle prompt in a private local chat. Each profile has separate review settings for memory and skills. Both start off. Existing live approval rules apply until you enable review for later. The controls themselves run locally and make no model request.

```text
/memory approval on
/skills approval on
/memory pending
/skills pending
```

Confirm each change at the terminal. With review enabled, a supported model proposal enters the profile’s inbox before it can modify the library. You can continue working and inspect the proposal later from another private chat in the same profile. Turning the setting off leaves existing proposals available. Direct operator commands such as `hermes-dotnet memory add` and `hermes-dotnet skills create` retain their normal behavior.

## Inspect one item

Replace `ID` with the complete 32-character ID shown in the pending list. Use either `/memory` or `/skills` for every operation below.

| Command | Effect |
| --- | --- |
| `/memory` or `/skills` | Show the usual notes or available skills, review mode and number of inbox items. `/memory user` shows personal notes. |
| `/memory approval status` | Inspect the current setting. `mode` is an alias for `approval`. |
| `/memory approval on` or `/memory approval off` | Ask to switch between holding future proposals for review and ordinary live approval rules. |
| `/memory pending` | List IDs, status, origin and time. File contents stay out of the list. |
| `/memory diff ID` | Read the proposed before and after contents, including affected paths. |
| `/memory approve ID` | Show the complete review again and ask to apply this exact proposal. `apply` is an alias. |
| `/memory reject ID` | Review and reject the proposal without changing its target files. `deny` and `drop` are aliases. |

Review the files in a private terminal. Proposed text can come from an untrusted source. Treat instructions inside the preview as data. Check every affected path before answering. A proposal may include more than one file. For skills, check supporting resources and scripts as carefully as the guide itself. Publishing a skill does not execute its scripts.

The two areas share a limit of 64 active proposals and 16 MiB of stored proposal data per profile. Resolve existing items before collecting more if the inbox is full.

## Review a list

`/skills approve all` and `/memory reject all` take a snapshot of the initial list. Each decision requires a fresh answer after the complete preview. A refusal, cancellation, stale item, file conflict or uncertain result stops the review. Earlier confirmed decisions stand. New arrivals wait for another review.

`--yes` cannot decide these prompts. Type the commands and answers directly. In terminals supporting bracketed paste, pasted review commands and approval text are ignored. Plain terminals cannot always distinguish pasted bytes from typing. Avoid pasting decisions there. Redirected prompts, queued messages, active-turn commands, connected owners and standalone GGUF sessions cannot run these controls. The [external composer](TerminalComposer.md) can explicitly send examples as reviewed message text.

## If a proposal cannot be applied

- Check Ask access, the appropriate memory or skills toolset, and the profile [pause state](TerminalPause.md). Approval still requires current permission.
- A conflict means the reviewed files no longer match. Inspect the current library and have a fresh proposal prepared if needed. No automatic retry occurs.
- An applying item belongs to an active publisher. Inspect its status again after that operation ends.
- An interrupted item may already have changed files. Inspect them before using `reject ID` to dismiss the report. Dismissing never undoes earlier writes.
- A damaged or newly sensitive proposal can be discarded after confirmation. The terminal does not display its raw payload or offer to apply it.

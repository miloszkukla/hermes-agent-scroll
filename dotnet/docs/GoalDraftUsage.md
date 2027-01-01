# Usage for goal drafts

`/goal draft OBJECTIVE` can make one paid request to the selected provider. Review the destination, model and objective before approving the send. Saving the proposed contract requires a separate decision. Declining to save, withholding a malformed reply or keeping an earlier goal does not undo a dispatched request.

The [current chat report](SessionReports.md) and [profile usage report](Usage.md) include drafts under the selected model ID. For example, to check a profile over an inclusive range of UTC days, run

```sh
hermes-dotnet --profile research usage --from 2027-01-01 --through 2027-01-31 --json
```

Drafts share ordinary model and service tier totals. There is no separate per-draft history. The accounting record contains no objective, generated contract, transcript, provider key or account identity. A draft can therefore leave a request on a chat with no messages. Drafting consumes none of the saved goal's turn budget.

## How to read the counts

1. Before dispatch, Hermes checks the reviewed private chat, route, model, chat revision and goal revision together. A stale selection, queued input or running automation blocks admission. A refusal before reservation records no request.
2. Immediately before the call, Hermes records one request with unknown usage. It uses that UTC day even if a reply arrives later. A crash or cancellation between reservation and delivery can leave a request that never reached the provider. The local count cannot confirm delivery or billing.
3. A complete usage report adds the provider's input, output and cached input once. Cached input is part of the input total. An explicit zero is a valid result. Absent, partial, contradictory or invalid counts leave the request unknown. The `unknownUsageRequests` field is a subset of `requests`.

The request uses the `normal` accounting category and sends no service tier override. A recognized reported tier is recorded separately. Missing tier information can leave **known tokens unpriced**. An ambiguous tier leaves usage unknown. See [tier accounting](FastAccounting.md) for rate eligibility.

The issuing store can settle its receipt once, including after an archive, model change or withheld reply. An API-managed chat cannot accept a private settlement. Deleting the chat removes its counts. Branching starts separate totals. Reopening the store, restoring a backup or importing native chat JSON preserves recorded aggregates without granting authority to replay or settle an earlier request.

## Checking a portable backup

Use two disposable profiles and synthetic counters for this check.

1. In one private, provider-bound chat, create a paused goal. Reserve two draft requests. Confirm the first with 23 input, 7 output and 11 cached input tokens and leave the other pending.
2. Run the normal `ProfileBackup.Preview` and `Create` workflow. Use `PreviewRestore` and `Restore` to create a different profile.
3. Compare daily and tier totals. Try the pending receipt on the restored profile, then complete it on the source.

The Linux .NET 11 Release check restored two requests, one unknown, and exactly 23 input, 7 output and 11 cached tokens. The restored chat had no goal, provider binding or messages. It rejected the original receipt and retained its totals when the source subsequently settled the request.

A separate Linux check stopped a synthetic client immediately after its reservation committed, while it still held the store open. Reopening the database in another process showed one unknown request, zero recorded tokens and no messages or goal. A newly constructed receipt could not settle it.

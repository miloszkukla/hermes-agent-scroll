# Codex turn usage

A private [Codex chat](Codex.md) records usage under `codex-app-server/<model>`. This keeps it separate from an ordinary provider using the same bare model ID. Check the [current chat report](SessionReports.md) in a saved conversation, open **Token usage** for the profile or run a local report.

```sh
hermes-dotnet --profile research usage
hermes-dotnet --profile research usage --from 2027-01-01 --through 2027-01-31 --json
```

Dates are inclusive UTC calendar days. Reports use the dispatch day, even when confirmation arrives later. The profile’s `unknownUsageRequests` count includes Codex requests whose token totals are unavailable. It also includes incomplete calls from other supported features. Unknown requests are a subset of the request count.

## When a request is counted

1. Hermes commits your question. Before dispatch it checks the private conversation, model, route and exact message again. A rejection before reservation adds no request.
2. Immediately before sending, Hermes records one request with unknown usage in a SQLite transaction. If Hermes stops between that commit and delivery, the report conservatively retains the request. This count cannot prove the server received it.
3. A verified usage report can settle that receipt once. The result adds reported input, output and cached input to the original conversation and model, even if a separate check prevents the answer from being saved. Cached input is included in input tokens. A confirmed zero is distinct from missing data.

Cancellation, a crash or an invalid usage report can leave the request unknown. Hermes keeps any earlier confirmed totals. It never retries a question or invents usage to fill a gap. A charge can still settle after archiving or changing the selected provider. Conversion to an API-managed conversation prevents settlement of an outstanding private receipt. Deleting a conversation removes its counts, and branching leaves prior counts on the original.

These are local observations. They cannot establish subscription allowances, account balances or actual charges. A [local rate card](Usage.md) applies only to its exact model keys. Treat estimates with unconfirmed requests as incomplete.

## Privacy and portability

The receipt adds no question, answer, login identifier, device code or account data to the usage ledger. The ordinary transcript still contains the messages you saved. Settlement requires a local, one-use ticket held by the originating store.

A [native profile backup](Backup.md) and native JSON transcript export preserve dated request totals, confirmed tokens and the aggregate unknown Codex count. Neither carries a working dispatch ticket or authorizes another call. Restoring an in-progress request leaves its usage unknown. Human-readable exports do not restore the usage ledger. Earlier archives and older clients without this metadata cannot reconstruct missing receipts, so an older export’s confirmed totals may be the only available evidence.

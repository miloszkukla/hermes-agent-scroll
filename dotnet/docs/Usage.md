# Token usage

Open **Token usage** in the desktop command center for the current chat and a summary across the selected profile. In a private terminal chat, `/usage` shows only the current conversation. Run the CLI's `usage` command to see the profile across conversations.

```bash
hermes-dotnet -p default usage
hermes-dotnet -p default usage --from 2026-12-01 --through 2026-12-31
hermes-dotnet -p default usage --limit 5
hermes-dotnet -p default usage --json
```

When working from source, replace `hermes-dotnet` with `dotnet run --project src/Hermes.Cli --`. Both date bounds are optional and inclusive. Dates use UTC. For one day, use the same value for `--from` and `--through`. The CLI's `--limit` controls the number of rows shown in each text section. Totals and JSON cover the full selection.

## Reading the numbers

- Input and output are tokens reported by providers. Cached tokens are reported separately and already represented in input where supported. Add input and output for the combined count. Never add cached tokens a second time.
- A request counts one recorded model call. A user turn can require multiple calls, especially with tool use or delegated work. Service-tier and Mixture of Agents records can count a request even when its token counts are incomplete. Other calls without usage reports can be absent from these totals. Context size estimates are independent of these counters.
- Daily totals use the UTC day when the usage report was recorded. Model totals use the model selected for the call, including an alternate subagent model. Changing the model later leaves prior entries intact.
- A session keeps its totals when renamed, compacted or archived. A branch starts with zero usage despite sharing earlier messages. Deleting a session removes its usage from the report. Imported sessions add their recorded totals, including any repeated imports.
- All-time reports include every session in this profile, including empty and archived chats. A date-filtered report includes only sessions with a usage record in that interval. Separate native profiles, messaging routes and gateway sessions have separate histories.

## Requested and reported service tiers

The **Service tiers** section compares what Hermes requested with what the provider reported. Each row groups requests by model and both tier values. These requests already count toward model, day, session and profile totals. Older or ordinary calls without tier information can appear only in the totals.

| What you see | How to read it |
| --- | --- |
| Requested `priority`, reported `default` | The provider reported a different tier. Hermes keeps both values and leaves these tokens unpriced. |
| Missing or no tier reported | The response had no tier. Hermes makes no assumption about the tier served. |
| Reported `unknown` | The response contained an unrecognized or conflicting tier value. |
| Unknown usage | The provider omitted some or all token counts, or the response ended without complete usage. Any reported tokens still count. These requests have no cost estimate. |

For example, one `normal` request with a `default` response uses 1,000 input tokens. A second request asks for `priority` and reports 600 input tokens. The input total is 1,600. Only the first 1,000 tokens can use the ordinary input rate. A third request with no token counts increases the request total to three and the unknown usage count to one.

Only complete, tier-tracked requests asking for `normal` and reporting `normal`, `default` or `standard` can use the profile's ordinary model rates. Other tier combinations, including fast requests, stay unpriced. Calls recorded without tier tracking keep the existing model pricing rules. A partial estimate covers only the eligible tokens with configured prices. An unpriced call can still incur charges. Check your provider's billing records for the actual amount.

The desktop lists up to 20 tier groups. The private chat command lists up to 12. For the full selection, use `hermes-dotnet usage --json`. The [service tier accounting guide](FastAccounting.md) explains the `serviceTiers` fields and how they relate to `estimate.unpriced`. Hermes matches model IDs before filtering sensitive display labels.

See [Fast mode](FastMode.md) and [terminal controls](TerminalFast.md) for how to request a service tier.

## Requests to several providers

A [Mixture of Agents](Mixture.md) question can make three or four billable requests. The usage report groups these by model and also shows a breakdown by destination. These are two views of the same requests. The desktop lists the first 20 destinations and uses an abbreviated route ID to distinguish endpoints at the same origin. Backups omit the original destinations.

A cancelled, unsuccessful or interrupted call can contribute to the total. If the provider never reported tokens, the request counts as **unknown usage**. Cost estimates cover known tokens only. See [request receipts](MixtureReceipts.md) for all outcomes.

## Optional cost estimates

Open **Settings → Model → Token prices** and enter rates for the exact model IDs. If a sensitive label was withheld in the report, use the original ID from your model configuration. Choose **Save prices** to update this profile immediately, even if you later cancel Settings. You can also create `profiles/<name>/pricing.json` under the native data root. Reopen **Token usage** or run `hermes-dotnet -p <name> usage` to see the estimate. Removing the file disables estimates. Hermes never fetches rates for this report.

The following example uses fictional prices in **USD per million tokens**.

```json
{
  "models": {
    "vendor/Exact:v1": { "input": 2, "output": 4, "cache_read": 0.5 },
    "local/demo": { "input": 0, "output": 0, "cache_read": 0 }
  }
}
```

For `vendor/Exact:v1`, suppose 1,000,000 input tokens include 400,000 cache reads and the model generates 250,000 output tokens. Regular input costs $1.20, cache reads cost $0.20 and output costs $1.00. The estimate is **$2.40**. Hermes rounds the combined amount for display. It uses four decimal places below one cent, shows `~$<0.0001` for positive amounts that would round to zero, and rounds exact midpoints to the nearest even digit.

**Missing rates stay unpriced.** Omit a category when its rate is unknown. Use `0` only when you want to count that category at no charge. Without `cache_read` in the example, the partial estimate would be $2.20 and 400,000 cached input tokens would be unpriced. Completely unpriced usage has no dollar amount. If a model reports more cache reads than total input, the estimate excludes both input categories for that model and still uses any known output rate.

With a card, `usage --json` includes `estimate.amountUsd`, `priced`, `unpriced`, `isPartial` and per-model results in `models`. Each token breakdown includes cache reads within input. A malformed card produces `pricingError` while the token totals remain available. No card leaves `estimate` absent.

Use UTF-8 JSON up to 256 KiB. Supply up to 1,024 case-sensitive model IDs of 1–512 characters, without control characters or surrounding whitespace. Each model needs at least one of `input`, `output` and `cache_read`. Use plain numbers between 0 and 1,000,000 with up to eight decimal places. Duplicate keys, quoted numbers, exponents and extra properties are rejected. An empty `{"models":{}}` leaves all usage unpriced.

The current card applies to the whole selected UTC interval, including usage recorded before the card changed. Matching uses the full model ID, including any prefix or version. Two providers reporting the same ID share one price. Undated historical counters have no model attribution and stay unpriced in **All time**. The ledger cannot separately price cache writes, rate tiers, subscriptions or per-request fees. These estimates are independent of provider billing.

[Native backups](Backup.md) preserve recorded token counters and exclude `pricing.json`. Check the rates for the recovered profile and add its own card to enable estimates.

## Activity and insights

Use `hermes-dotnet -p default insights --days 14` to compare recorded model usage with saved message activity. The default is 30 UTC days through today. A message belongs to the day and hour of its timestamp. The report counts visible transcript entries, including tool messages, archived conversations and messages retained behind a summary. Hidden summaries and synthetic replay instructions are excluded.

An active day has at least one visible message. Branches copy earlier messages with their original timestamps, so those messages contribute to each transcript's activity. Token counts remain attached to the requests that generated them. A session can have activity without metered requests or receive a usage report for a separate context summary.

Tool counts represent requests in assistant messages. A skill count represents a `skill_view` request with a recorded name. Either can include failed attempts. This differs from the [Star Map](Starmap.md), which tracks actual guide activation. Imported roles outside the recognized set are grouped as `other`. Tool and skill labels with unsafe characters, invalid lengths or more than 1,024 distinct names per category are also grouped under `other`.

For [messaging](Messaging.md#commands-and-persistence), `!usage` shows only the current conversation and `!insights 14` combines this sender's conversations in the same chat and thread. These reports omit model, tool and skill names.

## Historical records

Older native databases and Python `state.db` imports may have lifetime input and output totals without per-call dates or reliable model attribution. This portion appears as **undated** and under the **unknown** model. It contributes to all-time totals. It is excluded from date filters and the daily breakdown. The report still shows how many tokens were undated when a filter is active. The app does not infer a day from the last message or assign old traffic to today's selected model.

For example, an imported conversation containing 100 undated input tokens receives 20 new input tokens on December 31. Its all-time input total is 120. A report limited to December 31 includes 20 input tokens, and the undated count remains 100.

Cache and request counts are available only when recorded. A zero value can mean that the historical source supplied no detail. Native JSON exports preserve recorded daily and model counters in `_hermes_dotnet_usage`. Other tools may ignore this extension and retain only session totals.

These reports describe activity still recorded locally. Provider invoices can include usage from other applications, deleted conversations, requests lacking usage reports and separate pricing for cached or routed traffic.

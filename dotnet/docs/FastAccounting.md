# Reading service tier usage

Use a profile’s usage report to check which model requests asked for a faster service tier, what the provider reported and how much usage remains unpriced.

```sh
hermes-dotnet -p default usage
hermes-dotnet -p default usage --from 2027-01-01 --through 2027-01-07 --json
```

Dates include both endpoints and use UTC. In JSON, `serviceTiers` groups tracked calls by exact model ID, requested tier and reported tier. The groups are a breakdown of the tokens and requests **already counted** in the profile, model, date and conversation totals. Ordinary calls outside tier tracking can appear in the model totals without a tier row.

## Reading a row

- `requestedTier` records the actual request. A mode that chooses speed conditionally may send a `normal` request. The faster requests are `priority`, `ultrafast` or `fast`.
- `reportedTier` reflects the provider’s response. A missing value means no tier was reported. `unknown` means the response was unrecognized or conflicting. Neither confirms the price or service level.
- `requests` includes interrupted requests that reported no usage. `unknownUsageRequests` counts calls with missing or incomplete counters. They still count once. Known partial tokens remain in the totals. A zero count of reported tokens on an interrupted request does not establish a zero charge.
- `totals` includes cached reads within input. Do not add cached reads again. `unpriced` identifies tokens that cannot use the ordinary model rate, even if a rate card is installed.

The top-level `unknownUsageRequests` also includes unknown usage from mixture requests. The counts-only reporting path keeps this count while omitting model names and tier details.

## Which tokens receive a price?

The optional [profile rate card](Usage.md) contains ordinary model prices only. Hermes never multiplies a normal price to guess a fast price.

| Tracked request | Provider report | Ordinary model price |
| --- | --- | --- |
| `normal`, complete usage | `normal`, `default` or `standard` | Eligible |
| `normal` | Missing, unknown or any other tier | Excluded |
| `priority`, `fast` or `ultrafast` | Any report, including a downgrade | Excluded |
| Any request with incomplete usage | Any report | Excluded |

For example, one model can serve 100 ordinary input tokens and 40 priority input tokens on the same day. The report shows 140 input tokens. Only the 100 ordinary tokens are eligible for the rate card. The estimate can exclude additional tokens if a model, input, output or cache rate is missing. A partial estimate covers just the priced portion. Check the provider’s billing records for actual charges.

## History and portability

A request and its tier counters are saved in one transaction. The breakdown stores the model ID, tier labels and counters. Model IDs may reveal private project names. Archiving and compaction retain the breakdown. Deleting a conversation removes it. A branch starts without its parent’s charges.

Native profile backups and native session JSON exports retain tier details. Exporting a full session separately includes its conversation content, so handle the file as private data. A [profile restore](Backup.md) excludes `pricing.json`. Add a new card only after checking the restored profile’s prices.

Older databases and archives keep their original counters without invented tier labels. Historical ordinary model rates continue to apply where the original detail is available. Use a tier-aware client for new exports, reports and estimates. Older clients cannot distinguish fast tokens from ordinary model totals.

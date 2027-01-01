# How Hermes checks a reviewed goal

Starting, recovering or continuing a private goal includes every nonempty contract field as quoted data. Extra success criteria have their own numbered list. Verification describes what evidence to look for. It grants no permissions and Hermes never runs that field as a command. After an interruption the agent must inspect the current state before retrying anything with potential side effects.

## What counts as complete

Report concrete observations in this order.

1. Give the result for the outcome, or for the goal itself when the outcome field is empty.
2. If verification was specified, give its result separately.
3. Give one result for each additional criterion in order.

For example, a goal to publish a local guide might require working links and a list of supported systems. A useful report could read as follows.

> Created docs/release.md with two archive links. Link checker passed all 17 URLs. The examples list Linux and macOS.

The evaluator must quote each observation exactly in report order. Each quote must have 8 to 320 UTF-16 code units. Hermes checks the count, rejects overlaps and repeated quotes, and rejects bare completion claims or quotes copied directly from a requirement. Case, whitespace and equivalent Unicode spellings cannot turn a repeated quote into independent evidence.

Constraints, boundaries and stop conditions limit every step. They never add evidence slots. The evaluator is instructed to request human review when a limit is violated, a stop condition applies or the scope is uncertain. Only an explicit `continue` verdict can request another step. Hermes checks the quoted text against the report locally. Judging whether the observations are true and meet a natural-language requirement still depends on the evaluator. It cannot independently inspect files or repeat a test.

## Request boundaries

Before a run, Hermes estimates the longest recovery prompt and the separate evaluator request, reserving room for a short observation per required quote. It checks the actual report again before dispatch. The evaluator sees a fixed instruction and a JSON payload containing the goal, additional criteria, all nonempty contract fields and the complete latest visible assistant report. This check receives no tools, earlier chat messages, attachments or private reasoning.

The report may contain up to 4,000 UTF-16 code units. The entire evaluator input must fit both the route's available input budget and the 4,096-token estimate. Hermes withholds the check if the report would need shortening, if a field needs redaction or if it detects unsafe framing. An omitted passage might contain a reason to stop. Ordinary goals without a contract retain their existing handling of long reports.

A malformed, inconsistent or late evaluator response cannot authorize completion or continuation. The user sees a local explanation. Already reported valid usage still counts on cancellation. The judge never schedules a retry.

## Offline verification

The following command runs the application goal fixtures with synthetic providers, including checks for a one-token shortfall, withheld reports, quote order, cancellation and legacy behavior.

```sh
DOTNET_PROCESSOR_COUNT=1 dotnet test tests/Hermes.Application.Tests/Hermes.Application.Tests.csproj \
  -c Release -m:1 --disable-build-servers -warnaserror --filter 'FullyQualifiedName~Goal'
```

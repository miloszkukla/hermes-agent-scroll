# How Hermes checks a standing goal

An approved run can make a separate model request after each agent turn. The check uses the same selected chat provider and can incur an additional charge. It receives no tools. Only an explicit `continue` can request another agent turn, subject to the remaining turn budget and the host's approval checks.

The rules below apply to ordinary goals. For a [goal with a completion contract](GoalContractJudge.md), the evaluator needs the full report. It checks ordered evidence for the outcome, any verification step and each additional criterion. If the report would need shortening, Hermes stops for review.

## Give the evaluator something to check

Provide an objective of up to 4,000 characters. Optionally add up to 16 nonempty success criteria totaling up to 4,000 characters. For a release guide, two useful criteria might be “Write the guide under docs” and “Run the documentation validator and report the result.”

The latest reply should give concrete evidence for **each** criterion, including any earlier work that matters. A reply such as “Created docs/release.md. Validation passed 42 checks.” gives the evaluator separate excerpts for both criteria. Keep important details near the start or end of a long reply.

**A successful check means the model found supporting text.** The checker verifies that each cited passage actually occurs in the supplied report. It cannot verify the file, repeat the validation, establish that a claim is true or prove each excerpt supports its assigned criterion. Review the underlying work before relying on consequential claims.

## What leaves the chat

The check sends a fixed instruction and a JSON object containing the redacted objective, the ordered criteria and excerpts of the latest assistant's visible text. Earlier turns, tool results, separate reasoning fields and attachments are excluded. Text quoted in the visible reply can still be included. Hermes masks configured secrets and common credential patterns. Avoid putting private information in the goal or reply. Redaction cannot recognize every sensitive value.

The report is limited to 4,000 characters. For longer replies, Hermes keeps the beginning and end. It shortens these further to fit the smaller of the remaining input budget and 4,096 estimated tokens. If the full goal and criteria plus an excerpt cannot fit, no request is sent. Replies above 1,048,576 characters, detected inline reasoning tags and recognizable embedded base64 attachments also stop the check.

## How decisions work

| Decision | Effect |
| --- | --- |
| `done` | Requires one distinct exact quote per criterion in order, or one for the objective alone. Quotes must be 8–320 characters long. Generic claims such as “All tests passed” are rejected. |
| `continue` | Requests another step within the approved scope. It grants no new permission. |
| `blocked`, `needs_user`, `needs_external` | Stop for review of a blocker, required input or an external condition. |
| `wait` | Reports a delay of 1–1,800 seconds. The check never starts a timer to resume work. |
| `error` | Stops the run for review when there is no reliable decision. |

The checker accepts one strict JSON object of at most 8,192 characters. Duplicate or unexpected fields, incomplete evidence, mismatched streamed text, tool calls and invalid delay values fail the check. Reports are treated as untrusted data. Recognizable attempts to supply a verdict or impersonate the evaluator prevent acceptance of `done` and `continue`. These checks cannot rule out every form of misleading text.

The default request deadline is 30 seconds. On timeout or cancellation Hermes stops waiting and requests cancellation from the provider. A provider might still finish and bill the request. Hermes records valid usage reported before it stops listening and ignores later callbacks. Only local status messages are returned. The evaluator's free-form explanation, excerpts and provider error details never become continuation instructions.

A follow-up prompt repeats the redacted objective and criteria and gives priority to new user messages. Recovery prompts ask the agent to inspect current state with read-only checks and verify uncertain effects before retrying an interrupted action.

Automatic prompts appear as user-role messages in the transcript. Hermes recognizes their opening headers, including the timestamped continuation format from earlier versions. A question discussing a header in ordinary text remains a user request. Header recognition is a display and filtering aid. It never gives a message special privileges. See [how goal progress is saved](Storage.md#standing-goals) for the effects of interruptions, branching and export.

## Implementation and tests

The native implementation follows the six decisions and bounded reply excerpts in the [upstream goal manager](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/goals/manager.py). It requires explicit completion citations and treats ambiguous or legacy responses as errors. It evaluates a single reply without an accumulated evidence ledger or independent completion gates.

Run the offline evaluator tests from the solution directory with `dotnet test tests/Hermes.Application.Tests --filter FullyQualifiedName~GoalJudgeTests`. They use in-memory providers to exercise evidence checks, malformed replies, redaction, usage reporting, cancellation and a provider that blocks synchronously and ignores cancellation.

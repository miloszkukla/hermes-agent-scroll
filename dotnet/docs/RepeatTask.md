# Suggest a recurring report

In an idle private chat with a local project, try `Summarize status.md`. After Hermes reads the file successfully and answers, enter `/suggestions from-chat`. An ordinary reply never triggers this evaluation.

1. **Review what leaves the chat.** Check the endpoint, protocol, model, estimated cost, system instructions and exact JSON excerpt. Declining here prevents the request. Approving sends one text-only request to the chat's provider. It has no tools, retries or fallback route.
2. **Review what would be saved.** The evaluator can recommend a short title and a daytime schedule, or decline. If it recommends a report, inspect the full prompt, project, time zone and delivery details. Approving saves one pending suggestion. Declining leaves the inbox unchanged.
3. **Decide separately whether to schedule.** Enter `/suggestions` to see the list. Use `/suggestions accept 1` for the first displayed item or supply its ID. Review the current provider, next occurrences and access before confirming. `/suggestions dismiss 1` discards that proposal. Saving or accepting a suggestion does not run the report immediately.

## What qualifies

Use an active private chat with a direct provider connection. Enable Files and Routines and choose Ask or Read only. Finish any existing run and clear pending queue entries. Shared/API sessions, linked routine runs, remote or container workspaces, local GGUF sessions and Portal session-only authentication are excluded. The profile's pause control applies.

The latest visible turn must have a short English read or report request, successful `read_file` or `search_files` calls and a final text answer. Hermes checks up to 36 recent rows and 512 KiB, with up to 16 calls and eight regular project files. File names must be safe relative paths. Links, protected folders, SQLite files, file listings, redacted reads, incomplete searches, attachments, additional actions and ambiguous or sensitive requests can prevent an offer. The request limit is 480 characters and 60 words. If a turn does not qualify, ask for a fresh report on specific named files.

## Data and costs

The excerpt contains the request, sorted relative source names, up to 1,200 characters of the answer and a shortening flag. The answer can include information from files. Inspect it before allowing the request. The evaluator receives no raw tool results, earlier messages, draft, private reasoning, project instructions, memory or absolute workspace field.

The provider may charge for the request even if you decline to save the result. The estimate uses the profile's optional `pricing.json` and the output limit of at most 512 tokens. Missing rates appear as unpriced or partial. Reported token usage is counted separately from the chat transcript. The evaluation stops waiting after eight seconds. Cancellation cannot recall data already sent or guarantee that a remote provider stops billing.

The evaluator must return `NONE` or one JSON object with `name`, `schedule` and `prompt`. The prompt must repeat the user's request exactly. Hermes constructs the actual future prompt locally from the approved request and the observed file list. Allowed schedules are daily, weekdays, weekends or a named weekday between 07:00 and 20:59 in the local time zone. The proposed routine has no catch-up runs, no run limit and local delivery.

Hermes rechecks the chat lease, transcript, files, workspace, credentials, permissions and pause state through review. A changed destination or source requires fresh review. The pending inbox holds five items. A digest of the normalized request, sources and project identity suppresses duplicates while the corresponding record is retained. The pending definition itself contains the prompt and workspace path.

At scheduling review, the same project and safe source paths must still be present. The file contents may have changed. Future scheduled runs use the profile's model and ordinary unattended read-only permissions. The file list guides the report within those permissions. It does not create a separate filesystem sandbox. A future run can send file content to the approved model provider and incur additional charges.

## Comparison with main

[The upstream routine offer](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/cron/routine_offer.py) can check suitable turns automatically using the existing conversation context. The native command requires an operator request and explicit review of a fresh, bounded excerpt. It supports the local file-report subset and keeps scheduling separate from saving.

The [service](../src/Hermes.Application/RepeatTaskService.cs), [evidence checks](../src/Hermes.Application/RepeatTaskEvidence.cs) and [offline review tests](../tests/Hermes.Application.Tests/RepeatTaskReviewTests.cs) show the approval and revalidation boundaries.

# Stopping private background tasks and reviews

Use the [desktop](Desktop.md#independent-tasks-and-reviews) or [terminal](TerminalBackground.md) to start and manage a separate task in a private chat. A background task receives your instruction. A review receives an optional focus and up to ten recent saved messages. Review the provider, model and any read-only workspace access before approving. The foreground conversation can continue independently.

## Stop from another window

1. Open the **same local profile and original chat** in any desktop window or terminal.
2. Open **Background tasks** or run `/bg --list`. Match the task by its full ID.
3. Choose **Stop task** or run `/bg --stop ID` with that exact ID.
4. Refresh the list or use `/bg --show ID` to check the final receipt. An accepted stop can briefly appear as **Stopping**.

The first stop changes a running job to stopping in one database transaction. A second stop returns false. Partial IDs, a different chat, a different profile, an archived conversation and an API task cannot authorize a private stop. A foreground stop applies only to the foreground turn.

The original host owns the provider connection. It checks the stored request between model and tool calls and polls while a call is pending, normally every half second. A second client never needs to load another provider or send a replacement prompt. If the owner already committed the result, the stop loses the race and the completed receipt remains available. When the stop wins, Hermes discards any later answer. A provider can still charge for work it already performed.

## Why a cancelled task can still occupy a slot

A receipt describes what Hermes can deliver. Some providers ignore cancellation and keep running after Hermes has recorded **Cancelled** or a deadline has produced **Incomplete**. Such a call still occupies a slot until it exits or its process ends. Closing the owning host inside a running process does not free that slot prematurely.

| Scope | Limit |
| --- | --- |
| One private chat across cooperating local clients | Two simultaneous executions, counting background tasks and reviews together |
| One API-managed chat across owners | One execution, with separate API authorization |
| One host across all chats | Four tasks, including approvals in progress |

If a new task is refused, check the existing receipts and allow outstanding calls to exit. There is no automatic resubmission. If a process ends unexpectedly, the next receipt lookup or admission records its unfinished jobs as **Interrupted**. Already settled receipts keep their status.

## Embedding the controls

Use the same profile storage in each host. Check the original session ID and the selected job ID before requesting a stop.

```csharp
var jobs = host.Store.SideJobs(sessionId);
var selected = jobs.Single(job => job.Id == selectedJobId);
bool accepted = host.TryStopSideJob(sessionId, selected.Id);
var latest = host.Store.SideJob(sessionId, selected.Id);
```

A true return acknowledges the stop request. Read the receipt again for its final status. A false return can mean a stale selection, an earlier stop or work that has already finished.

The profile stores a random execution ticket, the parent session ID and a private/API discriminator alongside the receipt transaction. A live, user-scoped OS handle tracks the provider lifetime independently of the database connection. A running receipt and its execution ticket count once. Admission discards expired tickets under the same writer lock used to reserve the next slot. Tickets carry no prompt, answer, model credential or provider address.

See [receipt retention and usage](Storage.md#background-tasks-and-reviews) for what remains in the profile. Connected tasks use the [gateway owner’s controls](../src/Hermes.Gateway/README.md#background-tasks-and-private-reviews). A private stop cannot cancel a gateway task.

# Local Kanban board

Use the board for work that spans chats. Tasks, dependencies, assignments, comments and changes survive restarts. The board belongs to the selected profile, so the desktop app and CLI see the same records when they use the same home and profile. No provider connection is needed to use the board directly.

## Try a handoff

The examples use the published `hermes-dotnet` command. From the repository root, you can also use `dotnet run --project src/Hermes.Cli --` in its place. To keep this example separate, use the same `--home PATH` on every invocation and point it to an empty directory.

Create the first task and copy its returned ID.

```sh
hermes-dotnet kanban create "Collect release notes" --assignee writer --tenant launch --priority 5
```

Replace `PARENT_ID` with that ID. Repeat `--parent` to require more than one task.

```sh
hermes-dotnet kanban create "Review release notes" --assignee editor --parent PARENT_ID
hermes-dotnet kanban list --tenant launch
hermes-dotnet kanban status PARENT_ID running
hermes-dotnet kanban comment PARENT_ID "Included upgrade guidance."
hermes-dotnet kanban done PARENT_ID "Ready for review."
```

The second task moves from `todo` to `ready` when its last open parent finishes. Replace `CHILD_ID` with the second task’s ID to inspect its dependencies and history.

```sh
hermes-dotnet kanban show CHILD_ID --json
hermes-dotnet kanban list --status ready --assignee editor
```

Use `kanban assign ID NAME` or `kanban unassign ID` to change the owner. Use `kanban link PARENT_ID CHILD_ID` and `kanban unlink PARENT_ID CHILD_ID` to change dependencies. Use `kanban edit ID --title "New title" --priority 3` to change the task itself. A larger priority number comes first, then the oldest task. Use `--idempotency-key KEY` on creation to make retries return the same unarchived task.

## What each status means

| Status | Behavior |
| --- | --- |
| `triage` | Parked for clarification. Create with `--triage` or move here explicitly. |
| `todo` | Waiting for one or more open parents. |
| `ready` | Eligible to start. A new task with no open parents starts here. |
| `running` | Work has started. Requeue before reassigning or adding a parent. |
| `blocked` | Needs an intervention. Use `kanban block ID "Reason"` and `kanban unblock ID`. |
| `review` | Awaiting a decision. Use `kanban review ID "Summary" --assignee REVIEWER`. A `kanban changes ID "Reason"` handoff restores the implementer and rechecks parents. |
| `done` | Complete. A saved result is available to dependent tasks. |
| `archived` | Retained with its history and hidden from normal lists. Use `kanban list --archived` to include it. |

Moving a task to `ready` checks its parents. Both completed and archived parents satisfy dependencies. Adding an open parent to a ready child moves the child to `todo` immediately. Removing a dependency also recalculates eligibility. The database refuses cycles, missing parents and self-links. Reopening work rechecks dependent tasks and is refused while a child is running.

A dependency block waits in `todo` when a parent is open. Without one it becomes a request for input. Two consecutive blocks of the same kind after an unblock send the task to triage. The event history records the reason. Completing the task clears that counter.

## Run a ready task

Open a ready card and select **Run with agent**, or run `hermes-dotnet kanban run ID` from an interactive terminal. Add `--workspace PATH` to let the agent read project files. Leave it out to send just the task. Review the endpoint, model, directory, prompt, comments and prerequisite results before approving. This can incur model charges.

The operator starts each run. A separate conversation gets the approved task and, optionally, the read and search tools. It has no shell, editor, board tools, profile memory or automatic project instructions. A successful response goes to **Review** with a link to its chat. Mark it done after review to release its dependents.

Changing the task while approval is pending invalidates the run. Reassigning it while the model is working prevents a late answer from replacing the newer assignment. Cancellation or a failed call returns an unchanged assignment to **Ready**. A process crash can leave a card **Running**. Check its conversation and activity before returning it to **Ready**. The app never replays that run automatically.

## Model tools and approvals

When enabled for an interactive chat in **Ask** mode, every board tool requests approval. Approving a read shares the returned task information with the configured model. Review the arguments before approving a write. If another action changes the board while approval is pending, the write fails and the model must refresh its view.

| Purpose | Tool names |
| --- | --- |
| Discover work and inspect history | `kanban_list`, `kanban_show` |
| Create, assign and discuss | `kanban_create`, `kanban_assign`, `kanban_comment` |
| Change dependencies | `kanban_link`, `kanban_unlink` |
| Move, block, resume or finish | `kanban_transition`, `kanban_block`, `kanban_unblock`, `kanban_complete` |
| Review and hand back | `kanban_request_review`, `kanban_request_changes` |

The model receives a compact view. Lists default to 50 tasks and accept up to 200 per page. Use `next_offset` when present. Task details include up to 50 parents and children, 10 recent comments and 20 recent events. Long text fields can be shortened. Pattern-based redaction is applied to model responses. Keep secrets out of board data.

## Storage and scope

Each profile has one local SQLite database at `<home>/profiles/<name>/kanban.db`. Transactions keep dependency changes, promotions and history together. A database with another schema is refused. Use a separate home for this port and keep the original Python databases intact.

An assignee is an ownership label. Changing status never starts a program or launches a worker. Tenants filter one board and can be inherited from the first named parent. They do not grant separate access. This local workflow excludes a distributed dispatcher, automatic agent runs, remote notifications, timed wake-ups, file uploads, external project worktrees and PR checks.

Run the offline board suite from the repository root with `dotnet test tests/Hermes.Board.Tests/Hermes.Board.Tests.csproj -m:1`.

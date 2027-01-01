# Review parallel work

Ask Hermes to divide a task, for example “Have one subagent check the test suite and another review the release notes.” The model can propose a `delegate_task` call. Read each goal, the extra context, the model and the available tools in the approval. Choose **Allow once** to start that batch. Each child can incur additional model charges. The parent waits for all the results.

## Watch a task

Choose **Subagent activity** from **Activity** or enter `/agents` in the chat. The shortcut beside a streaming reply opens the same panel. `/tasks` is an alias. A task number belongs to its batch. Use the short identifier beside it to distinguish repeated numbers. The [terminal controls](TerminalWorkers.md) support individual tasks too.

![Subagents running alongside a parent conversation](images/subagents.png)

| Action | What to expect |
| --- | --- |
| **Details** | Review the activity recorded by this client and the saved outcome of a private task. |
| **Steer** | Send a short correction to one live child. A queued correction can arrive too late. In a private chat, Hermes indicates when the child reads it. |
| **Stop** | Confirm a request to cancel this child. Other children and the parent continue. Check the final state before relying on the result. |
| **Transcript** | Ask the connected gateway for a page of child messages. Only text is shown. Choose **Next page** to request more. |
| **Live log** | Request a snapshot from a connected owner. A native owner offers activity labels. Other gateways can supply richer logs. |

The panel refreshes while work is active. Use **Refresh** to check an idle conversation. A connected owner can have background tasks even after the parent has finished. Opening a child view keeps the parent mounted. A worker cannot take over the composer or receive the parent's next draft.

A second private client can see saved states and findings. It cannot steer or stop the running child. With a gateway, control depends on what that owner exposes to the mounted conversation. An unconfirmed request can still have taken effect. Review the current state before trying it again.

## Native limits

- Use **Settings → Subagents** for the model, number of workers and tool-round limit. The defaults are four workers per batch and ten tool rounds each. A limit of zero workers disables the tool. A batch can have at most eight.
- The private agent needs **Ask before changes** and the Delegation toolset. A separate child model can receive the goal, supplied context and any results it reads. Review that route before approval.
- A child can read and search an available project and use its own task list. Each task can narrow the available tools. An empty tools list requests a text-only answer. A child cannot run shell commands, write files, delegate again or choose a new provider.
- The native runtime runs a finite batch. Cancellation, a provider failure, a forced wrap-up at the tool limit and a lost owner have distinct outcomes. An interrupted child stays interrupted after restart. Pausing holds new batches and new instructions. Use **Stop** to interrupt already admitted work.

## Expose a project on a gateway

For a [local API server](Server.md), select a dedicated project directory and enable delegation for this launch only. Configure the API profile and set the server key first.

```sh
hermes-dotnet serve --workspace /path/to/project --allow-delegation
```

The native WebSocket owner uses its current parent model. The project must exclude the whole home, profile storage and filesystem root. The Files and Delegation toolsets must be enabled. Interactive approval remains required. HTTP requests, unattended jobs and group messages never receive this option. Other gateways follow their own tool and approval policies.

## What survives a restart

Each parent retains its latest 50 finished task records plus running tasks. A completed child can have a short, redacted finding. Failed, interrupted and cancelled records keep status and timing. This separate table holds no raw child transcript, steering message or provider credentials. It stays out of portable profile copies and private branches. A native gateway rewind removes records tied to discarded prompts.

The parent's ordinary history still includes the delegation request and tool response. Those messages can contain goals, context and findings, and can travel with normal history copies and exports. Review them before sharing. Text redaction cannot guarantee removal of every sensitive detail.

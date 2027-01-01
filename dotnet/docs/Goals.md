# Goals and recurring checks

A **goal** lets the agent take several turns toward one objective. A **loop** repeats a question after a delay. Use a [routine](Routines.md) instead when you need scheduled jobs with separate conversations and a delivery destination.

Both modes work in a private local chat on the desktop or in an interactive terminal. A single client owns the chat while it runs, including the time between checks. Keep that client open. Other local clients can see committed results and request a pause.

## Work toward a goal

On the desktop, type `/goal` and choose an objective, optional success criteria and a turn limit. Choose **Save goal** to leave it paused. **Review & run** first saves your changes and then shows the destination, context and remaining budget. Declining keeps the saved goal paused. Your draft and pending files stay separate from the automatic prompts.

![Desktop goal editor](images/goal-editor.png)

In the terminal, you can build up the same goal one line at a time.

```text
/goal set Prepare a release checklist for the current project
/subgoal add Identify the exact test command from the project documentation
/subgoal add List any prerequisites the documentation mentions
/goal show
/goal resume 3
```

Read the objective and criteria before authorizing a run. The example allows three agent turns. Each turn can make several model requests and tool calls. The agent must still ask for operations that need approval. The evaluator may make one additional model request per answer. A turn limit does not set a price limit.

| Interactive command | Effect |
| --- | --- |
| `/goal --max-turns 4 OBJECTIVE` | Start with a proposed limit. Without a limit the default is five. The supported range is 1–250. |
| `/goal set TEXT` | Save a new paused objective. Replacing a goal clears its previous criteria. |
| `/goal edit TEXT` | Revise the objective while retaining criteria. Review again before starting. |
| `/subgoal list`, `/subgoal add TEXT`, `/subgoal remove 2` | Review the criteria or change them by number. `/subgoal remove all` clears them. |
| `/goal pause`, `/goal resume` | Pause or review the remaining turns. If the limit was used up, resume proposes a fresh budget of the same size. |
| `/goal resume 2` | Propose a fresh two-turn budget. The lifetime turn count remains available. |
| `/goal clear` | Remove the objective and criteria after confirmation. Sent messages remain in the transcript. |

The [goal evaluator](GoalJudge.md) checks the last reply for quoted evidence. **Done** means the model found the required evidence in that reply. Independently check any consequential result. Only a clear decision to continue allows another turn. A request to wait leaves the goal paused for the operator. A completed goal must be edited or replaced before it can run again.

## Review a completion contract

A contract records the **outcome**, how to **verify** it, any **constraints**, the allowed **boundaries** and **when to stop**. You can fill in the [desktop editor](DesktopGoalContract.md) or type the fields yourself in an [interactive terminal](TerminalGoalContract.md). Saving fields locally makes no model request. The verification field describes evidence and never authorizes a command.

![Scroll to Completion contract in the goal editor](images/goal-contract-editor.png)

To ask the saved model for a proposal, type `/goal draft Check the release manifest` in an idle private chat. A new chat may first need an empty conversation for [usage accounting](GoalDraftUsage.md). Review the objective and destination. Sending it allows [one potentially billable request](GoalDrafter.md) without chat history, workspace data or tools. Review the proposed fields before saving. Declining a proposal keeps your previous goal.

![Review of a proposed goal with all five fields](images/goal-contract-wide.png)

**Saving a draft leaves it paused.** You can inspect and edit it before allowing a run.

```text
/goal contract
/goal contract verification Compare file sizes against the manifest
/goal resume 1
```

The last command offers one agent turn and a separate [completion check](GoalContractJudge.md). Read the exact terms, model and turn budget before accepting. A completion check can assess the evidence the agent reports. You still need to verify important results yourself.

Use `/goal contract clear verification` to remove one field. Use `/goal contract clear` to remove all five while keeping the objective and criteria. [Clear saved fields before opening that goal with an older client](GoalContractStorage.md#storage-and-compatibility).

## Check for a change

Type `/loop` in the desktop composer to open **Recurring checks**. In the interactive terminal, type the command with a task. For example, in a workspace with a build report, use the following.

```text
/loop every 5m Check the build report and quote its latest status --times 6 --later --until The report says the build succeeded
```

![Desktop recurring check editor](images/loop-editor.png)

- **Interval** accepts 30 seconds to one day. Examples include `30s`, `5m` and `1h30m`. Each interval starts after the previous check finishes. Slow replies cannot cause overlapping or catch-up checks.
- **Self-paced checks** start one minute apart. When reports repeat, the delay doubles up to 15 minutes. A changed report restores the one-minute delay.
- **First check** runs immediately after approval unless `--later` is present. Resuming a partially used loop starts with a five-second delay.
- **Check limit** defaults to five. Use `--times N` for 1–100. An exhausted loop needs a new reviewed schedule. The native client declines `--forever`.
- **Stop condition** follows `--until`. It adds a tool-free model check after each successful answer. A model assessment that the condition is satisfied ends the loop. A final `LOOP_COMPLETE` line outside a code block can stop an unconditional loop. With a condition, the marker alone cannot establish success. Inspect **Manage loop** for the reason.
- **Controls** include `/loop status`, `/loop pause`, `/loop resume` and `/loop stop`. Pause a running loop before removing it. Use `/loop -- TEXT` to treat the rest of the line as a literal prompt.

Automatic prompts stay visible as expandable entries in the conversation. They do not execute slash commands, insert pending attachments or expand [workspace references](WorkspaceReferences.md). Use a normal reviewed message to share file contents.

## Stop, inspect or recover

Use **Stop** in the running desktop window or Ctrl+C in the terminal. Another terminal using the same profile can inspect or pause the owner.

```sh
hermes-dotnet sessions goal ID
hermes-dotnet sessions goal ID pause
hermes-dotnet sessions loop ID
hermes-dotnet sessions loop ID pause
```

Replace `ID` with the chat ID. Pausing cannot undo an operation already in progress. A denied action, queued user input, an interrupted request, a changed model destination or an invalid evaluation can pause work. Review the most recent response and check external effects before resuming. No alternate provider is selected during these runs.

A private chat can keep a saved goal and a loop, with only one active at a time. The owner reserves a turn or check in [local storage](Storage.md) before sending it. After a crash that reservation remains counted, even if the request never arrived. Opening the application, viewing status or reconnecting cannot restart it. A branch or portable backup carries visible history without the original run permission or timer.

## Connected conversations

The gateway owns its own state. Use **Activity**, `/controls`, `/goal`, `/loop` or `/heartbeat` to inspect the controls it offers. The [gateway client](../src/Hermes.Gateway/README.md) rereads the displayed state before submitting a change. If a goal resume also proposes a message, the desktop shows that message for a separate decision. A gateway can change while a request is in flight. Inspect the result after a disconnect before acting again.

The native session server serves scoped API conversations. Its shared clients do not inherit local private goals, loops or approval permissions.

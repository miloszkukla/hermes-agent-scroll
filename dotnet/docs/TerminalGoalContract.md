# Review a goal in the terminal

Use an idle private `hermes-dotnet chat` in the foreground with the saved provider and model. Finish active work, handle queued prompts and clear staged files or skills first. Use a terminal at least 72 columns wide and 14 rows high. Temporary model, speed or reasoning choices, `--yes`, redirected input, connected chats and unattended runs cannot authorize drafting.

## Ask for a proposal

Type `/goal draft Check the release archives for missing files` directly into the terminal. Use one line of up to 2,000 characters. Omit credentials and private information.

1. If this prompt has no chat yet, Hermes asks to create an empty **New chat** for accounting. It stays empty if you decline a later step.
2. Check the exact objective, model, provider endpoint and charge warning. Approval allows one drafting request. The provider receives the drafting instruction and objective without chat history, tools or project files. Use Ctrl+C to cancel. A dispatched request may still incur charges.
3. Review the current goal, proposed objective, completion contract and turn limit. Saving replaces the goal in this chat and leaves it **paused**. Declining keeps the previous goal. Hermes does not add the drafting exchange to the transcript.
4. Type `/goal resume` when ready to review and authorize work. The run review includes the complete contract. Each subsequent resume requires fresh approval. Tool permissions still apply.

Type the exact `NEXT` phrase and fresh code shown on each intermediate page. On the final page, type the displayed `GOAL` phrase and its code to approve that action once. Enter alone or Escape declines. Pasted input and old answers cannot approve. After interruption or a stale review, check `/goal show` before retrying.

## Define the fields yourself

Use `/goal set Check the release archives` to save a paused objective. The following commands need no drafting request. Each change has a separate save review.

```text
/goal contract outcome Both release archives contain the expected files
/goal contract verification Compare both archive listings to the manifest
/goal contract constraints Keep the archives unchanged
/goal contract boundaries Only the release directory
/goal contract stop_when A manifest is missing
```

Every field accepts one line of up to 1,000 characters, with 3,000 across all fields. Verification describes the evidence to look for. Entering it never executes a command. Constraints, boundaries and stop conditions guide the agent and evaluator. Existing access controls still determine what tools can do.

- `/goal contract` displays the saved fields. `/goal show` includes the goal, criteria and budget.
- `/goal contract clear verification` removes just verification. `/goal contract clear` removes all fields while retaining the objective and criteria. Use a current client to clear the contract before opening this goal with an older client.
- `/goal edit TEXT` and `/subgoal add TEXT` preserve the contract. Replacing a contracted goal shows what will be removed.
- For one combined review, type `/goal set Check release files`, press Alt+Enter and add a line such as `Verification: Compare the two file lists`. Finish with Enter. A direct objective or `/goal --max-turns 3 OBJECTIVE` with field lines gets a save review followed by a run review. Use `/goal -- TEXT` for a literal objective instead of field parsing.

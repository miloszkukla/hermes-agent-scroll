# Drafting a completion contract

Use `/goal draft OBJECTIVE` in an attended private chat. The first provider review covers one potentially billable request. A separate save review lets you check the proposed fields and the previous goal. Accepting a proposal saves a paused goal. Starting or resuming it requires another decision.

Enter an objective of up to 2,000 characters on one line. The selected model receives a fixed instruction and the complete objective in a JSON object. The request has no chat history, workspace input, tools, fallback, reasoning setting or service-tier override. Drafting never executes verification text or adds a chat message. If the objective exceeds the available input budget, shorten it and review the new request.

The reply must be a single JSON object with exactly five string fields. Each nonempty field is a single line of up to 1,000 characters, with at most 3,000 characters combined. These limits count UTF-16 code units. Unknown fields, duplicate keys, fences, private data and unreadable text invalidate the proposal. At least one field must be nonempty.

| Field | What to check |
|---|---|
| `outcome` | The end state that would satisfy the goal |
| `verification` | Evidence that would prove the outcome |
| `constraints` | What must remain unchanged |
| `boundaries` | Which work is in scope |
| `stop_when` | When to stop and ask for help |

## Provider compatibility and accounting

Chat Completions, Responses and Anthropic use a dedicated single-request decoder. It accepts one visible assistant reply. Streaming Chat Completions needs a successful stop and a final `[DONE]`. Responses needs a completed message matching the streamed text. Anthropic needs one closed text block, an end-of-turn reason and a final message stop. Inconsistent snapshots, hidden output, tool blocks and interrupted streams cannot become drafts. Some compatible services omit these confirmations or include extra output. Such replies can be refused even when ordinary chat works.

The request asks for at most 2,048 output tokens. The decoder limits the received body to 2 MiB, the stream to 4,096 frames and the candidate text to 24,576 UTF-16 code units. There are no automatic retries.

A failed or declined save can still incur provider charges. Complete terminal usage is counted even when the draft is withheld. Missing counters leave an unknown charge and can still accompany a valid proposal. Partial, malformed or conflicting counters leave usage unknown and invalidate the proposal. Review [draft accounting](GoalDraftUsage.md) before choosing to send another request.

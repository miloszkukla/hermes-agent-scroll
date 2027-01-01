# Review a request from another chat

In Avalonia, keep typing in your current chat when another chat asks a question or needs permission. The other tab shows **Review**. The **Needs input** button in the header counts all waiting requests and opens the oldest one, including a request from a running chat whose tab you closed.

![Two chats waiting for input while you type in a third chat](images/pending-requests.png)

1. Choose **Review** beside the chat title, or choose **Needs input**. Hermes saves the draft you are leaving and focuses the chat that asked. If the draft conflicts with another edit, resolve that conflict first.
2. Check the chat name and the operation or question. For an approval, choose **Allow once** or **Deny**. For a question, choose an answer, type one, or choose **Skip**.
3. If another request remains, review it separately. Switching tabs by itself grants no permission.

The focused chat can still open its own ordinary dialog while other chats wait. If focus moves to another chat during review, the old dialog closes. Use the badge to review the request again while it is still live. The [busy input](BusyInput.md) shortcut cannot answer a question, steer a turn or interrupt it with text you began typing before that chat asked for input.

## When a request disappears

Stopping the turn, withdrawing the question, settling it in another client or losing the connection invalidates its controls. An approval from a previous turn, agent or gateway connection cannot authorize a new request with the same name or ID. When a gateway reports open questions on a restored chat, each needs a fresh review. After a lost response acknowledgement, check the chat before acting again. The desktop never resends your earlier decision.

Waiting requests stay in this window’s memory. The window holds up to eight live requests per chat and 64 in total. Additional approvals are refused and additional questions are skipped. The normal chat history and tool records may still contain answers or the results of approved work.

Project setup, computer-use actions and the public reader keep their stricter foreground checks. This feature does not add password, administrator or permanent-permission prompts. It does not collect requests from a different agent or another local process.

## Compatibility

This follows the per-chat approval and clarification behavior in Hermes main at `3adeaf6889d7`, particularly `apps/desktop/src/store/prompts.ts`, `clarify.ts` and `session-dot-state.ts`. Avalonia uses its existing review dialogs and a tab action. The gateway client checks the issuing session and live request before writing the response. A JSON-RPC server request has only its request ID on the response wire, so conflicting IDs on a single connection across different chats cause a disconnect. Session-scoped approval responses can safely use the same ID in separate chats.

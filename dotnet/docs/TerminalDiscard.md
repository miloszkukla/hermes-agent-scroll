# Review a lost gateway turn

After a gateway restarts mid-turn, it can mark an input `unknown`. A tool or external process may already have acted. Check the original conversation and any external effects before deciding whether to resolve it. **Do not resend the prompt to see what happened.**

## In a connected chat

Connect to the same owner and profile that accepted the turn. Replace the example session and admission IDs with the full, case-sensitive values from your gateway.

```sh
hermes-dotnet gateway chat --executable hermes --gateway-profile research --resume SESSION_ID
```

The chat heading and `/q` list unknown admissions by execution generation. Enter the following commands separately at the idle prompt.

```
/q
/discard ADMISSION_ID
```

The selected ID identifies **every unknown admission in the same execution generation**. This can include corrections sent during that turn. Review the gateway profile, owner, session, generation, full set of affected IDs, waiting IDs and queue state. If anything is missing or unexpected, press Enter to decline. Type `y` or `yes` after the review to confirm once.

- The owner can settle a captured result or mark an interrupted execution. Resolving the turn does not replay its input, undo changes, stop an external process or delete the chat.
- The original Python gateway can start waiting work immediately, including work that arrives during or after review. Only proceed if that is acceptable. Check the queue again afterward and reopen the conversation for new replies.
- The command leaves private drafts and staged images alone. It never submits them as part of the resolution. Finish pending side tasks before reviewing the generation.

On reopen, the chat and `gateway history SESSION_ID` show `[interrupted]` beside user messages the owner has marked as interrupted. The original text stays intact. The absence of this marker does not prove that the turn finished. JSON history keeps its existing fields.

## From an attended shell

```sh
hermes-dotnet sessions discard SESSION_ID --gateway --admission ADMISSION_ID --executable hermes --gateway-profile research
```

Specify exactly one full session ID and one admission ID. The shell uses the same gateway selection and credentials as [gateway chat](CLI.md). You can select an existing local owner through its configured executable, a native API origin, an SSH host or an authenticated remote URL. Use the same connection options as the original chat. The shell requests a summary of that session without loading its transcript or answering open requests. It never starts or recovers an owner. There is no title search, latest selection, bulk mode or automatic confirmation.

`--profile` selects local preferences. Use `--gateway-profile` with an executable or SSH to select the owner's profile. A native `--origin` uses that API's profile and `API_SERVER_KEY`. A `--remote` URL uses its own credentials. Check the displayed owner and session before confirming.

Use an attended terminal with paste protection. Type the command and confirmation separately. Redirected streams, `--yes`, pasted confirmation, private chats, background turns and scripted command input cannot authorize a resolution. A one-shot prompt blocked by an unknown turn exits with code 3 without submitting.

## If a result is uncertain

The client rechecks the owner and selected admissions after confirmation. A changed or unverifiable review stops the operation. If the connection drops or the reply cannot be verified after dispatch, the owner may have completed the resolution already. **Do not retry automatically.**

In the original connected chat, type `/discard` alone. After an uncertain reply, the first subsequent `/discard` only checks receipts for the previous group, even if you supply another ID. It sends no new decision. If every receipt is still unknown and the group matches, a later `/discard ADMISSION_ID` starts a fresh review.

If only some members settled, a receipt cannot be verified or the connection changed, reopen the exact chat on the original gateway, read the transcript and check `/q`. The terminal keeps the pending review only while you remain in that chat on the same connection. A separate shell invocation has no access to it.

The shell returns 0 for a confirmed resolution, 1 for a refusal, decline or unavailable review, 2 for invalid usage or a missing terminal, and 3 for an unconfirmed result. Ctrl+C before dispatch cancels with code 130. A confirmed resolution describes the admission's final state, which can include a failed or interrupted turn. If refreshing the queue then fails, the terminal reports the confirmed outcome and asks you to reopen the chat.

See [queue, steering and stop controls](TerminalQueue.md) for ordinary waiting messages.

# Watch one private reply

Open the **same private chat** in two local, attended terminals under the same OS account and Hermes profile. Use `/sessions` and `/resume ID` to select the chat. Each window must already be entitled to open it. An invitation grants access to one ephemeral assistant preview. It grants no chat access, approval rights or control of a turn.

Use trusted terminals with bracketed paste and a working alternate screen. Keep screen recording, logging and clipboard synchronization off while exchanging the invitation. Anyone with the code and access to that local chat could use it first. An assistant can repeat private context even when its reasoning, tool calls and the user prompt are excluded from the preview.

## In the sending window

1. Type `/live share`. Check the profile and chat ID. Answer the fresh confirmation at the keyboard. `--yes` cannot answer it.
2. Copy the complete invitation from the temporary screen. Press Enter to hide it and arm one reply. Esc revokes it. The viewer has two minutes to connect.
3. Use `/live status` to check for a viewer. The command never prints the code again. To replace it, type `/live stop` and start a fresh share.
4. Type one new plain text prompt. The sender uses the selected provider and ordinary approvals. The preview ends with this turn. A fast reply may finish before a viewer sees any partial text.

The chat must be idle and unarchived, with its own configured model and no pending queue, goal, loop, draft, attachment or staged skill. History recall is disabled while armed. Pasted or restored text and workspace references cannot consume an invitation. If refused before submission, an ordinary unsent draft is available for private review. Other slash commands and changes of chat stop sharing. A queued follow-up never inherits it.

During the turn, type `/live status` to check the connection or `/live stop` to end the preview while leaving the provider turn running. The independent `/stop` command interrupts the turn.

## In the viewing window

1. Type just `/live watch`. Check the displayed chat. Paste the complete code into the masked invitation field, then press Enter separately. Esc cancels.
2. Watch the current visible assistant segment. Each update replaces the previous preview. A blank update clears it. Large previews show only the part that fits, and segments over 64 KiB can be omitted. Changes are sampled, so intermediate states can be skipped.
3. Press Esc or type `/live stop` and press Enter to leave. The view stays read-only even after the connection ends. Other typed or pasted input is ignored. Leaving does not interrupt the sender. Use `/history` after leaving to read saved replies.

The viewer makes no model request, writes no partial transcript and sends no chat input. A connection can last up to 30 minutes. Disconnection, expiry or revocation requires a new invitation. There is no reconnect or replay of a spent code.

## Scope and troubleshooting

Use the attended native `chat` editor. Gateway sessions, locally managed GGUF chat, scripted input, redirected streams and batch mode cannot share or watch. Never put an invitation in a command, argument, prompt, file or environment variable. The terminal rejects the recognizable invitation prefix in ordinary message input and avoids retaining it in editor history. It cannot remove a command already recorded by an external shell or a terminal recorder.

If the view is unavailable, compare chat IDs, profile homes and OS accounts. On Unix both processes also need the same temporary directory. A long `TMPDIR` can exceed the platform's socket path limit. Confirm the sender has a fresh invitation and is using the selected chat's original provider. Leave the viewer before trying again. Do not send the code in chat for troubleshooting.

The two-window terminal flow was exercised with Linux pseudo-terminals. Windows and macOS terminal behavior has not been verified here.

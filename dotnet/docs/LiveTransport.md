# Private live reply transport

Live viewing is off by default. It lets one local viewer see a temporary preview of one private assistant reply. The writer keeps the chat lease, approval prompts and all turn controls.

## Before sharing

Open the same private chat in two native clients under the same OS account and profile. In an attended terminal, the writer uses `/live share` and the viewer uses `/live watch`. Enter the complete `hermes-live:` invitation in the dedicated masked field. Keep it out of ordinary prompts, shell arguments, messages and recorded screens. Check `/live status` on the writer and use `/live stop` to revoke the invitation.

The invitation expires after two minutes without a viewer. A connected view lasts at most 30 minutes and ends when the reply closes. An unsuccessful connection can consume the invitation. Start a fresh share if needed. A dropped or revoked view cannot reconnect, take over the writer or repeat a prompt. A turn already underway can continue privately.

Use a directly entered text message. Sharing excludes API-managed, archived and remote chats, automatic turns, queued work, attachment submissions and workspace expansions. Consent for a specific chat and turn never transfers to a branch or restored profile. The writer checks for a changed chat, route or queued input again when saving the prompt.

**A preview can contain private information.** The assistant may repeat earlier context, even when separate prompt, attachment, tool and reasoning fields are excluded. Credential filtering is a precaution. Share only with a trusted viewer. Both clients already have the local profile’s normal file access.

## What crosses the pipe

The viewer receives a bounded replacement for the visible assistant text, its revision and the sequence number of the latest saved message. It receives no transcript dump, tool arguments, prompts, draft, queue text, approval request or provider credential fields. The viewer cannot submit, steer, approve or stop a turn over this connection. The writer closes the invitation if a viewer sends data after authentication.

The writer keeps only the newest preview. Slow or disconnected viewers never have to acknowledge a token. Each saved row starts a new preview boundary. A stale snapshot cannot supply text for a newer row. Oversized or unsafe text can clear the preview. A short response can finish before any text appears. Read saved messages and usage from the normal local history. Sharing stores no additional copy of the reply, no invitation and no replay log in the conversation database or backup.

## Scope and limits

- Both ends use a current-user-only .NET named pipe on the local machine. On Windows the clients also need matching elevation. On Unix, give both clients the same short, trusted temporary directory (`TMPDIR`). Different sandboxes or an excessively long socket path can prevent discovery. There is no network listener, discovery file or gateway fallback.
- A forced process exit on Unix can leave an inert socket name in the OS temporary directory. It contains no invitation or transcript. A new share uses a fresh name. Hermes never scans for or deletes old socket names.
- Each invitation contains 32 random bytes encoded as 43 unpadded base64url characters following the prefix. The pipe name is derived from the secret and scope. Knowing the name alone does not authenticate a peer.
- Both ends bind the exact profile name, physical home directory, database file, session ID and creation time. Fresh challenges and HKDF-SHA256 derive independent peer proofs and a one-way traffic key. AES-GCM authenticates and encrypts the ordered frames, including heartbeats and the closing record. The raw invitation never travels over the pipe.
- The transport accepts at most 64 KiB of UTF-8 per preview. It coalesces updates to at most eight per second and sends an idle heartbeat about every two seconds. A connection is limited to 16,384 frames and 64 MiB of authenticated frame bodies. Handshake and individual I/O waits are bounded. Missing support, a changed identity or invalid data closes the view.
- This is a local convenience for users with profile access. It cannot protect against software already able to inspect the writer’s memory, screen or private files. A viewer can retain information it has already seen.

# Private memory and skill write inbox

A proposed change can include the full old and new contents of several private files. Keep the profile directory, its SQLite files and any copies private.

## Review a proposal

Use `/memory approval on` or `/skills approval on` in a private chat. Each setting belongs to the current profile and starts off. With review enabled, a supported tool stages its proposed changes for a later decision. With review off, future requests use the usual permission checks.

1. List proposals with `/memory pending` or `/skills pending`.
2. Open one with `/memory diff ID` or `/skills diff ID`. Check each file and its proposed contents.
3. Use `approve ID` or `reject ID` after the matching command. For example, `/skills reject ID` discards a pending skill change without writing its files.

Disabling review leaves existing entries in the inbox. Open the proposal again before deciding. Another window may already have decided it. An outdated selection cannot approve a replacement. Approval still requires the corresponding toolset, the active profile's permission to write and the original private chat. Restore an archived chat before approving its pending changes.

## If a write stops

| State | What you can do |
| --- | --- |
| Pending | Inspect the proposal and approve or reject it. Reject damaged proposals and request fresh ones. |
| Applying | Wait for the publisher. Closing its window or database connection alone does not release an active operation. |
| Interrupted | Inspect the affected files on disk. A write may have finished, failed or changed only some files. Reject the entry to dismiss the record after inspection. Dismissal leaves the files as they are. |

Hermes saves the entire proposal before starting publication. Exactly one client can claim the reviewed entry. A live publisher holds an exclusive file lock across asynchronous file operations. After the publisher exits unexpectedly, the next inbox read checks the original marker before changing the entry to **Interrupted**. For a missing marker or a version-one upgrade, see [recovering interrupted operations](OperationRecovery.md). A slow publisher keeps its claim. Reopening the inbox never retries the write.

A conflict means the tool rejected a changed or unsafe target before publication. Review current files and request a new proposal if necessary. A failure during publication or while recording the outcome leaves an interruption record. An unreadable interruption can still be dismissed. Check the actual library first.

Deleting the source chat removes its pending proposals and ordinary receipts. An applying or interrupted entry survives deletion so that a possibly incomplete publication remains visible to the original profile. Branches, API-managed chats and other profiles cannot take over a proposal.

## What is stored

The native `conversations.db` stores settings in `library_modes` and proposals in `library_inbox`. A record identifies the profile, source chat, area and origin (`chat`, `learn` or `review`). It has a random ID, creation and change times and a decision state. A pending, applying or interrupted entry also contains the exact UTF-8 JSON plan. It uses profile-relative paths, file identity and byte-for-byte before and after images. A null image means the file is absent. Empty files, byte order marks and line endings retain their original meaning.

A checksum binds the stored bytes to their entry. It detects accidental corruption and misplaced data. Anyone with database write access could also replace the checksum. The tool separately checks the plan, target identities and previous contents before writing.

Limits apply to both areas together within each profile.

- Up to 64 active entries and 16 MiB of stored JSON in total. Interruptions count toward both limits.
- Up to 1.5 MiB of JSON, 64 files and 1 MiB of combined before and after data per entry.
- Up to 256 KiB per individual file image. A tool can impose a smaller limit.

When the inbox is full, resolve pending or interrupted entries before staging more. Hermes removes the payload and checksum when a proposal is applied, rejected, dismissed or ends in a conflict. It keeps at most 100 recent settled receipts. SQLite pages or its write-ahead log may still contain older bytes.

Inbox settings, proposals and receipts stay outside [portable backups](Backup.md), conversation exports, search and model replay. The originating chat can still contain related text and tool calls. Previously published notes and eligible skill guides follow the ordinary backup rules. A restored profile starts with both inbox modes off.

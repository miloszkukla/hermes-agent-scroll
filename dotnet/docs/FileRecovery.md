# Recover an earlier file after restarting

Live [file checkpoints](../src/Hermes.Tools/README.md#undo-a-file-edit) keep earlier bytes in memory. To keep one version across restarts, select it while the checkpoint is still available and review **Retain**. Only this action adds a recovery record. An ordinary edit, approval, chat save, chat archive or shutdown never opts in.

**A retained version is a plaintext copy and may contain sensitive information.** The review shows the complete earlier text, its encoding, size and digest, the chat, project and profile. The profile database and any copies or journals of it can contain those bytes. Protect the profile directory and any system backups.

## Use a private chat

Use an idle local chat with Ask access and file tools enabled in both the current client and saved profile. Finish or clear queued work and stop running automation first. Pausing Hermes blocks recovery actions. Retained versions belong to one chat. Switching chats or branching does not grant access to another chat’s versions.

### On the desktop

1. Enter `/file-history` in the chat where Hermes edited the file. Beside an earlier version, choose **Keep…**. Check the path, the full contents and the plaintext warning. Choose **Keep in profile** to retain it.

   ![Reviewing the exact earlier text before keeping it](images/retained-review.png)

2. After restarting, return to that chat. Enter `/retained` or choose **Retained versions…** in file history. The list shows metadata only. Select **Compare** to open the saved text and compare it with the current file.
3. Choose a new path in **Save earlier version as** and select **Review copy**. Check the path and bytes in the confirmation. You can cancel at either step. To remove an entry later, choose **Forget…** in the list and review the removal.

   ![Inspecting changes to a retained file before copying it](images/retained-compare.png)

### In the terminal

In an attended private terminal, use the following commands. Replace each placeholder with the full 32-character lowercase ID shown by the preceding list.

1. Run `/file-history` to find the checkpoint and relative path. Choose a file that existed before that edit.
2. Run `/retain-version CHECKPOINT_ID "docs/release notes.md"` and inspect the plaintext warning and contents. Approving keeps the version until you explicitly forget it. Declining leaves the live checkpoint unchanged.
3. After a restart, reopen the same private chat with `hermes-dotnet chat -r CHAT_ID` in the same profile. Run `/retained` to see retained IDs, paths, dates and sizes.
4. Run `/compare-retained VERSION_ID` to inspect the retained text and its differences from the **current workspace file**, including subsequent hand edits. A missing file appears as a deletion. When the current file is linked, unreadable, binary, too large or unsafe to display, the comparison is marked unavailable.
5. Run `/save-retained VERSION_ID --as "docs/recovered notes.md"` to review the exact new path and contents. Approval creates a new file within the original project. Its contents become available to ordinary workspace tools and may appear in version control. The original, live checkpoints and retained copy stay unchanged.
6. Run `/forget-retained VERSION_ID` and review the removal. This removes one recovery record. Copies you already saved stay on disk. Database and journal pages, prior exports of independently visible chat content and system backups can survive removal.

The terminal accepts only directly entered commands. Recognized paste events, steering, the message queue, retries, restored prompts, connected terminals, unattended invocations and automatic confirmation with `--yes` cannot run these operations. The model has no recovery tool. No recovery action calls a provider.

## Limits and safety

- Each profile holds at most 20 versions, each up to 64 KiB of original bytes. A full profile requires explicit removal before another version can be kept. There is no automatic eviction. The same checkpoint and path can be retained once at a time.
- UTF-8 and byte-order-marked UTF-16 are supported. Saving preserves the bytes, including any byte-order mark and original line endings. On Unix, new copies have mode `0600`. Executable permissions are never restored.
- Choose a relative project path up to 1,024 UTF-8 bytes. Existing paths, the original path even after deletion, parent traversal, protected files and linked destinations are rejected. Saving never overwrites a file or runs shell commands.
- The profile tree, database, chat lifetime and original workspace are checked by identity. If the project disappears, is replaced or moves, listing and forgetting still work in the original chat. Comparison and saving require the original workspace. On Unix the private conversation database must belong to the current user with mode `0600`.
- Approval applies once to the reviewed selection. If another operation changes it, permissions change or a destination appears, start again with a fresh review. After a crash, inspect the destination before retrying. There is no automatic replay or cleanup of uncertain files.
- Recovery records stay outside chat messages, model tool results, recall, command history and portable profile backups. An existing chat, workspace file or other copy may independently contain the same text. Restoring a portable backup cannot restore a retained version.

## Archive, delete or move a profile

Archiving a chat preserves retained versions and ends its live checkpoints. If you need a live version after archiving, retain it **before** archiving. To access retained versions again, restore the original chat with `hermes-dotnet sessions restore CHAT_ID`, then reopen that chat. Chats with retained versions are excluded from automatic pruning.

Before permanently deleting a chat or changing its ownership to an API-managed chat, save any copies you need to new project files and forget each retained version. The database refuses those ownership changes while retained versions remain.

Do the same before moving the profile, replacing its database, or switching to a restored backup. Copying a profile folder or database can copy sensitive plaintext but does not transfer recovery access. If the database was already moved, return to the original profile and database before attempting recovery.

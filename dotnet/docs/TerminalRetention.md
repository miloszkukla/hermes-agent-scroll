# History retention in the terminal

Automatic deletion starts **off**. Each profile has its own choice. Inspect it from the shell or at the idle prompt of a private local chat.

```sh
hermes-dotnet autoprune
hermes-dotnet -p research autoprune status --json
```

```
/autoprune
/autoprune status
```

Status reads the current choice, available disk space and a bounded estimate. It never asks for approval, records a choice, runs a cleanup or sends a prompt to a model. A held queue stays intact. The shell's JSON report can be redirected or used in scripts.

## Review a choice

| Private chat | Shell | Effect after confirmation |
|---|---|---|
| `/autoprune on` | `hermes-dotnet autoprune on` | Enable permanent deletion for eligible future archives. Enabling again starts a fresh window. |
| `/autoprune off` | `hermes-dotnet autoprune off` | Disable automatic deletion and low-disk reminders. Previous deletions remain permanent. |
| `/autoprune later` | `hermes-dotnet autoprune later` | Snooze low-disk reminders for seven days. **An enabled policy stays enabled.** |

The aliases `enable` and `yes` request On, `disable` and `no` request Off, and `snooze` requests Later. Every request shows the profile and full deletion terms. Read the review, then type `y` or `yes` to save this one decision. Enter or any other answer declines. Neither a command alias nor `--yes` answers the confirmation. Saving a choice never deletes a chat or starts a maintenance pass.

Use an attended terminal with paste protection and unredirected input, output and diagnostics for changes. A pasted command or answer cannot approve deletion. Resolve queued inputs and wait for an active turn to finish before changing the choice in chat. Gateway, shared API, queued, steering, batch and one-shot prompts cannot choose a policy. If the profile or its choice changes during review, inspect status again.

Close other clients using the same profile before enabling deletion. If dispatch is paused, leave automatic deletion disabled until the profile can be reviewed and enabled normally. An older or unverifiable database stays protected. Restoring a backup does not transfer authorization to delete chats.

## What can be deleted

Only a recorded private interactive chat explicitly archived **after** the latest activation can qualify. Both its archive and its last activity must be at least **90 full days** old. Earlier archives stay protected. A qualifying maintenance pass can delete up to 100 eligible chats in 24 hours. Low disk space never shortens the waiting period.

Pinned, linked and unfinished chats, unsent drafts and protected sessions are excluded. Deletion removes the transcript, attachments stored in it and session metadata. **There is no undo.** Workspace files and existing backups are unaffected.

In the JSON report, `healthy` indicates whether the saved policy can be verified. Check `estimateAvailable` before using `eligibleCount` or `estimatedBytes`. A true `truncated` means the estimate covers only the first 100 candidates checked. Estimated bytes measure stored message data. SQLite may reuse that space internally, so the disk's free space might not increase.

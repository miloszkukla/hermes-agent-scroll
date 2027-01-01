# Reuse a question in the desktop app

In a private chat, focus the composer and press **Up** when it’s empty. You’ll see the most recent eligible question you sent in this chat. **Alt+Up** lets you browse while keeping an unfinished draft. Opening history sends nothing and creates no branch.

| Key | Action |
| --- | --- |
| Up | Go to an older question. |
| Down | Go to a newer question. After the newest one, return to your original draft. |
| Alt+Up or Alt+Down | Move between questions even with selected text or a multiline edit. |
| Esc or **Back to draft** | Return to your draft, including the caret and selection. |
| **Send** | Submit only the text visible in history as a new message in the current chat. The normal Enter or Ctrl+Enter setting applies. |

A completion menu takes the arrow keys first. In a normal nonempty draft, the arrows move the caret. While browsing multiline text, plain Up and Down stay within the text until you reach the first or last logical line. Use Option for Alt on macOS.

![Editing an earlier question while the saved draft stays separate](images/desktop-input-history.png)

## Drafts, edits and files

Your current draft stays separate from the history editor. Files staged for the draft stay with it. Sending recalled text does not resend a previous attachment or include any files you have staged. A successful send brings back your original draft and files.

When you leave an edited entry and return to it, you’ll see your changes. This also works for identical questions, after loading earlier transcript pages and when new messages arrive. Clearing the editor never deletes the original message. Edits stay in memory in this window when you switch tabs, reopen a closed chat, or undo an archive. You’ll return to the ordinary draft. Browse back to the same question to find your edit. Sending that edit or clearing it and leaving the entry removes the temporary copy. Closing the window or changing profiles or connections asks before discarding unsent history edits. Choose **Review and copy edits** to copy anything you want to keep. A crash loses temporary edits. The editor resets its undo stack between entries and chats.

If another window saves a different draft, sending a recall stops. Choose **Compare drafts** to review your original draft against the version on disk. Neither version is replaced by the recalled text. Your staged files stay in this window. If the conversation, provider or queue changed, return to your draft, check the chat and browse again.

To change the history you are continuing from, leave input history and use `/rewind` or press Esc twice. A branch gets its own history and draft.

## What qualifies

History works in an idle, private conversation on this device. It is unavailable in shared, connected, group, archived and running local-model chats, during another turn, or with pending work. A recalled send uses the ordinary model. Clear any temporary reasoning or speed selection and disconnect live viewing or the public reader before sending.

Recall skips automatic prompts, commands, embedded guides, expanded workspace snapshots, attachment-only messages, reviewed mixtures, hidden controls and detected credentials. Credential detection cannot recognize every private value. Review the text before sending. Typed file references in an edited recall are literal text. To run a command or attach current project files, return to the ordinary composer and enter them there.

Each step checks a bounded window of up to 512 nearby visible messages and up to 64 candidate user messages. Text over 16 KiB is skipped. Up to 32 entries per chat and 128 per window can hold temporary edits. If an edit reaches a limit, copy it before clearing the field to continue. No separate history file or profile-wide list is created.

See [busy input](BusyInput.md), [workspace references](WorkspaceReferences.md) and [model options](ModelOptions.md).

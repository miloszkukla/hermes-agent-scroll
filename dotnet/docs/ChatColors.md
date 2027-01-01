# Chat and project colors

Use a color to recognize a saved private chat in the desktop sidebar and its tab. The small vertical mark is separate from the running dot, unread label and current selection. Hover over the row or tab to see the color name and whether it comes from the chat or its project. Screen readers can announce the same information.

## Choose or clear a color

- **One chat** — Open **Chat actions** beside a saved chat or select its active tab. Choose **Chat color**, pick a named swatch and choose **Apply**.
- **A project** — Enter `/projects` in a private chat or use **Manage projects…** in the folder menu. Choose **Manage → Project color**, pick a swatch and choose **Apply**.
- **Clear a chat override** — Choose **Use project color**. If the chat has no inherited color, choose **No override · follow project color**. The chat can then inherit a project color later.
- **Clear a project color** — Choose **No project color**. Chats with their own colors keep those choices.

Each picker offers the same twelve named colors. Use **Cancel** or Escape to leave the choice unchanged. If another window changes the color, archives the owner or changes the chat’s project while you are choosing, reopen the picker and check the new state before applying.

## Which color appears?

A chat’s own color takes precedence. Otherwise, the chat follows the [named project](Projects.md) with the closest matching folder. For example, if both `app` and `app/mobile` are registered in different projects, a chat in `app/mobile/tests` follows the mobile project. Leaving that project uncolored keeps the chat uncolored. Equal matches use the oldest project.

Archiving a project temporarily removes it from inheritance. An enclosing active project can then supply the color. Restoring the project restores its place in the match. A chat’s own choice survives a rename, archive, restore, folder change or context compression. A branch has its own identity and starts with its project’s color.

## Local scope

Choices belong to this profile’s saved chats and projects. A fresh unsaved tab, a shared API chat and a connected gateway session have no private color controls. Open tabs retain their marks when a search or project filter hides the corresponding rows.

The local conversation database stores the owner ID, a swatch number and a revision for each choice. Clearing keeps the revision for stale-window checks. Deleting the owner removes its choice. Colors are excluded from portable backups, exported conversations and model requests. Changing a color leaves chat order, folders, drafts, attachments, queued messages, read state and provider approvals unchanged.

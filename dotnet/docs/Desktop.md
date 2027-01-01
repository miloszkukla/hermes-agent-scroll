# Hermes Desktop

This is the native Avalonia application. It shares local conversations, tools and settings with [hermes-dotnet](CLI.md). The screenshots use disposable profiles and deterministic replies from a test provider.

![First launch with the model, connection and import choices](images/first-run.png)

## First conversation

Extract the archive for your platform. Open `desktop/Hermes.Desktop` on Linux, `desktop\Hermes.Desktop.exe` on Windows or `desktop/Hermes.app` on macOS. Leave the libraries next to the executable. The portable builds include .NET 11. You still need access to a model.

1. Choose **Set up a model**. The first launch waits for your selection.
2. Select a provider preset. With Ollama running locally, the default address is `http://localhost:11434/v1`. Use **Load models** or enter the ID of an installed model. With LM Studio, start its local server first. For a hosted model, review the HTTPS address, protocol and variable name. A temporary key lasts for this app process. The [Nous Portal](Portal.md) option uses a device code.
3. Save your changes. The composer shows the selected model. Choose **Chat only** from the shield menu and enter a question. Press **Enter** to send. Turn off **Press Enter to send** in **Settings → Behavior** if you prefer a multiline editor.
4. To work with files, open **Project**, choose a folder you trust and set the permission level. Try a read-only request such as “Which file defines the build, and how do I run the tests?” Expand a tool result to see what the model received.

The model on an existing conversation can be changed through the composer or `/model`. Saving a new provider endpoint can send earlier messages and tool results to the new provider on subsequent turns. Open a fresh chat if you need to keep those contexts separate.

**Settings → Model → Fallback models** lets you configure [alternate providers](Fallbacks.md) for outages. You review each switch before any conversation content goes to the proposed destination. Use **Token prices** on the same tab for optional [cost estimates](Usage.md).

## Appearance

Open **Settings → Behavior → Appearance** or enter `/theme`. Preview a palette, choose an accent or enter its six-digit hex value, change the artwork or remove it, and adjust the font and chat text size. Apply the preview, then save Settings. Cancelling restores the previous appearance. Some palettes have only a dark version. Enter `/skin solarized` to start from a particular palette.

![Appearance settings with the Classic Hermes palette selected](images/appearance.png)

## Background work

Select **Settings → Behavior → Show Hermes in the system tray** to add a menu on desktops that support it. Use the menu to bring Hermes forward, minimize it, start a new chat, open the local routine inbox or quit. Minimizing keeps the application running and leaves the taskbar or Dock entry available. Closing the main window still exits. An open dialog takes priority over tray actions.

An accent dot on an inactive tab means a direct chat turn ended while you were elsewhere. Open that tab to clear the dot. The tray tooltip reports counts without showing conversation titles or messages. The tray preference belongs to the current profile on this device.

## Files and permissions

| Selection | What the agent can do |
| --- | --- |
| **Chat only** | Respond using the conversation, profile instructions and explicit attachments without tool calls. |
| **Read only** | Use eligible read tools, inspect the selected project, browse skills and follow a plan. Project instructions and saved context can reach the model. |
| **Ask before changes** | Also request operations such as edits, shell commands, delegation or external connections. Read the approval each time. |

**Settings → Tools** can narrow the available groups. `/tools` previews the interactive selection locally. Discovery of tools from [MCP](MCP.md) servers has its own approval step. Toggling a tool group does not scrub earlier transcript content. Start a new conversation after changing which instructions, memories or skills may be included.

**Offer tools through search** lets the model look up enabled board and MCP tools by name instead of sending every schema in each request. The model can search the current list, inspect a schema and call one matching tool. Approval still shows the underlying action. The list is rebuilt from the permissions on each turn.

**Desktop controls** lets the agent request a project file preview, show or hide a pane or suggest an appearance change. Each action needs approval in the active local chat. Opening the terminal pane runs no command. The preview status action reports which preview is visible and does not capture the screen. Theme proposals still open the picker for your review.

The right rail opens the file browser, command runner, Git changes, web sources, activity, memory and find panel. These are operator actions. The shield controls the model's access. Preview an image before attaching it or use **Attach excerpt** to share a text selection from the file viewer. The Git and command panels require your approval. The latter runs one command at a time. Local execution uses your account privileges. [Docker or SSH](../src/Hermes.Tools/README.md) can route shell commands elsewhere. The project file tools still operate locally.

![File edit awaiting a decision](images/approval.png)

`/checkpoints` lists recent file-tool edits in the current live session. `/undo` proposes restoring the latest one. Review the diff again. Checkpoints are temporary and do not cover shell commands, Python programs or changes made by other applications. Keep important work under version control.

Use `/file-history` or `/file-history src/App.cs` to inspect the differences for one file. Compare the earlier and later versions or save an older revision to a **new** project file. Review the approval before writing. If the file changed independently, Hermes can block a restore to protect your edits.

## Conversations, tabs and drafts

- Use the conversation menu to pin, rename, branch, export, archive or remove a chat. Archived conversations can be restored. **Edit in a new branch** starts a copy before the selected prompt. `/retry` resends the last prompt in a new branch and may incur a separate charge.
- Open a second local conversation with **Split chats**. Each pane has its own composer and streaming turn. Selecting a pane changes the active tools and shortcuts. Narrowing the window collapses the split and preserves the conversations in tabs.
- Use **Chat activity** for the current plan and background jobs. **Stop** requests cancellation. A server may have received the request already. Type a correction during a turn and press **Ctrl+G**. Local steering is recorded between model or tool steps. If the turn ends first, the text stays in the composer.
- To schedule a separate follow-up in a local chat, type a message during a turn and choose **Queue → Queue draft as a new turn**. Up to 12 messages and their attachments are stored in the profile. Use **Review saved queue** to edit, reorder or remove them. Stopping, closing or restarting holds unsent turns. Review the destination and choose **Resume queue** to continue. Only delivered messages appear in chat search and exports.
- Local text drafts are saved when navigating or closing. Before leaving unsent attachments or connected drafts, Hermes offers to keep editing, save locally or discard. Local drafts and their attachments are unencrypted. Reopen the same profile, connection and chat to recover a saved input.
- Search titles and transcripts from the sidebar. Use `/recall` for [filtered cross-chat recall](History.md). `/compress` reduces the context sent to future calls while retaining the stored transcript. `/usage` shows reported token totals.
- Open `/context` to check how instructions, tools and messages use your model’s budget. `/compress --preview --keep 3` previews a cut while retaining the three newest user exchanges. `/insights 14` shows two weeks of local activity by UTC day and hour.

![Side-by-side local conversations](images/split.png)

## Attachments, speech and images

Drop files on the window or use **+**. Each turn accepts up to five files. Inputs are limited to 5 MiB per file and 256 KiB of extracted UTF-8 text. Text-layer PDFs, supported Office documents, notebooks and text files are read locally. For PNG, JPEG, GIF or WebP input, choose a vision-capable model and enable image input. Click an attachment to review it or remove it before sending. **Ctrl+Shift+V** imports a clipboard image on demand.

Use the microphone menu to [record or transcribe](Speech.md) and review the result before sending the draft. The speaker button offers speech playback or export. [Image generation](Images.md) uses its own provider and approval. Find generated images under **Artifacts** or `/images`. Markdown and HTML code blocks have a static reading view. Saved [web sources](Web.md) can be searched without reloading any page.

## Agent library

Use **Agents** to create or switch profiles or [import a profile](Migration.md). A profile holds conversations, settings, an optional identity, memory, skills, a board and schedules. Profiles separate stored data within your account. Anyone who can read the profile folder can read its contents.

| Action | Use |
| --- | --- |
| `/personality` | Choose a built-in reply style for this chat. |
| `/projects` | Group related folders, choose a working folder or browse the [project library](Projects.md). **Use as default** changes where later chats start. |
| `/soul` and `/memory` | Edit the agent identity for new chats or review saved notes. |
| `/skills` and `/hub` | Browse, create or transfer skills. Search the [official catalog](SkillHub.md) offline and approve an exact package preview before installation. |
| `/learn` | Review suggestions for [memory and skills](Learning.md). Model calls and writes need separate decisions. |
| `/journey` | Explore your [Star Map](Starmap.md) of skill activity. Choose whether to show memory notes. |
| `/backup` and `/restore` | Preview an [unencrypted local archive](Backup.md) or restore it as a new profile. Saved gateway drafts are excluded. |
| `/kanban` | Create and link [tasks](Board.md). Choose whether to run a ready task and review its result. |
| `/cron` | Review [routines](Routines.md). Enabled routines run while the desktop scheduler is open. Check the missed-run preference before switching profiles. |
| `/inbox` | Filter routine reports, mark them read or unread, and open the linked conversation when available. |
| `/api` or `/webhooks` | Configure the authenticated [loopback API](Server.md) and [incoming webhooks](Webhooks.md). Preview events locally before enabling a route. |
| `/messaging` | Start or stop configured [messaging adapters](Messaging.md). Each sender and thread has an isolated chat route. |

A separate subagent model can be configured in **Settings → Subagents**. Subagents receive their individual task and permitted read access. **Connections** configures web, MCP and [A2A peers](A2A.md). [Python execution](Code.md) requires an explicit interpreter, local project, Terminal tools and approval.

## Connect to a gateway

The plug button opens the gateway connection dialog. Inspect the destination before supplying a credential. The remote owner controls the sessions and tools. Use the same menu to reconnect or return to this device.

| Connection | What to provide |
| --- | --- |
| Installed Hermes CLI | The executable for an existing upstream installation and its profile. |
| Native .NET server | The loopback URL and bearer key of a local `hermes-dotnet serve` owner. |
| WebSocket ticket | A socket URL and one-use ticket. Reconnect needs a fresh ticket. |
| Remote Hermes server | A server URL, session token or bearer token and optional proxy credentials. |
| SSH gateway | A trusted OpenSSH target with non-interactive key authentication, an existing Hermes install and a known host key. Enter the port separately or use the SSH configuration. |

Use **Save address** to name a remote server or SSH destination. The profile stores addresses and connection preferences in `gateway-addresses.json`. Credentials stay out of bookmarks. Selecting an address fills in the connection dialog without contacting the server. Review the machine, profile and executable before connecting. Starting a remote gateway is a separate choice. **Forget** removes the saved entry and leaves the remote service and local drafts alone.

![An example SSH connection with explicit permission to start the remote gateway](images/ssh-connection.png)

A connected server can support **Group chats**. Members may use different providers. Room text is shared with participating agents. A mention selects responders for that request. If the owner restarts with a previously accepted prompt waiting in its queue, review pending work before resuming. See [gateway connections](../src/Hermes.Gateway/README.md) and [native owner recovery](../src/Hermes.SessionServer/README.md).

## Shortcuts

On macOS use Command in place of Ctrl. The command center and slash suggestions provide the same actions without remembering shortcuts.

| Keys | Action |
| --- | --- |
| Ctrl+K or Ctrl+Comma | Open the command center or settings |
| Ctrl+N, Alt+N or Ctrl+T | New chat |
| Ctrl+Tab, Ctrl+Shift+Tab, Ctrl+W | Next tab, previous tab, close tab |
| Ctrl+Shift+S | Split or keep the focused chat |
| Ctrl+B, Ctrl+L | Toggle the conversation list or focus the composer |
| Ctrl+F, Ctrl+Shift+F, Ctrl+Shift+H | Find in the current chat, search history or recall excerpts |
| Ctrl+O, Ctrl+Shift+V | Choose a project or paste a clipboard image |
| Shift+Enter, Ctrl+Enter | Insert a line break or send |
| Ctrl+G, Esc | Steer a running turn, or dismiss the active panel before stopping a turn |

## Start with a chosen profile

```sh
./desktop/Hermes.Desktop --home /path/to/data --profile research --new --workspace /path/to/project
./desktop/Hermes.Desktop --home /path/to/data --profile research --session SESSION_ID
./cli/hermes-dotnet desktop --dry-run --json
```

`--workspace DIR` and `--model ID` imply a fresh composer. An existing session keeps its model and project. The launcher sends no prompt. For development runs from source use `dotnet run --project src/Hermes.Desktop -- --new`. For setup failures check `hermes-dotnet doctor` under the same home and profile.

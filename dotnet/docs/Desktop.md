# Hermes Desktop

This is the native Avalonia application. It shares local conversations, tools and settings with [hermes-dotnet](CLI.md). The screenshots use disposable profiles and deterministic replies from a test provider.

![First launch with the model, connection and import choices](images/first-run.png)

## First conversation

Extract the archive for your platform. Open `desktop/Hermes.Desktop` on Linux, `desktop\Hermes.Desktop.exe` on Windows or `desktop/Hermes.app` on macOS. Leave the libraries next to the executable. The portable builds include .NET 11. You still need access to a model.

1. Choose **Set up a model**. The first launch waits for your selection. Choose **Local server**, **Hosted service** or **Custom endpoint**.
2. Select a provider preset. With Ollama running locally, the default address is `http://localhost:11434/v1`. Use **Load models** or enter the ID of an installed model. With LM Studio, start its local server first. For a hosted model, review the HTTPS address, protocol and variable name. A temporary key lasts for this app process. The [Nous Portal](Portal.md) option uses a device code.
3. Choose **Use model**. The composer shows the selected model and keeps any draft you typed before setup. Choose **Chat only** from the shield menu and enter a question. Press **Enter** to send. Turn off **Press Enter to send** in **Settings → Behavior** if you prefer a multiline editor.
4. To work with files, open **Project**, choose a folder you trust and set the permission level. Try a read-only request such as “Which file defines the build, and how do I run the tests?” Expand a tool result to see what the model received.

![Local or hosted model setup](images/model-setup.png)

Use the model selector or [`/model`](ModelOptions.md) to change one chat. Try `/reasoning medium` to review a reasoning effort for direct messages. `/reasoning reset` restores the configured effort. When the destination, protocol or key variable changes, **Review provider** shows the previous origin, the proposed URL and the model. A chat imported or restored without a known destination also needs review. **Switch provider** applies to this chat. Sending the next message can share previous messages, attachments and tool results. The draft stays in the composer until you send it. Open a fresh chat to keep those contexts separate.

**Settings → Model → Fallback models** lets you configure [alternate providers](Fallbacks.md) for outages. You review each switch before any conversation content goes to the proposed destination. Use **Token prices** on the same tab for optional [cost estimates](Usage.md).

To keep frequently used model IDs at hand, open `/model` and choose [Favorites](FavoriteModels.md). Stars stay with this profile and provider. Selecting a favorite fills the form. Review the destination and possible cost changes before applying it.

Use [model filters](ModelVisibility.md) in the same window to hide an ID or keep a manual entry offline. Search includes hidden models. These choices do not switch the model in a chat.

## Reply to a message

In an idle private chat, choose the arrow beside Copy. Select a passage, check the exact excerpt and choose **Use quote**. Write your question and send it as plain text. The [quote](ReplyContext.md) accompanies just that turn. Click a saved quote header to reopen the message.

![A reply with a short quotation from an earlier message](images/quote-response.png)

To annotate a message privately, enable [Quick reactions](Reactions.md) in **Settings → Behavior**. Choose a reaction with the smile button. Selecting it twice removes it. Reactions stay in the local database and never accompany a model request.

## Copy a reply or paste an image

In an idle private chat on this device, use `/copy` to copy the latest available assistant reply. Type `/copy 2` for the second assistant response, including earlier conversation pages. [Numbering and filtering](ResponseSelection.md) apply even when a tool call or an interrupted reply left an empty row. A single reply can contain up to 1 MiB of text. Review sensitive answers before copying because other applications may keep clipboard history.

Use `/paste` or Ctrl+Shift+V to attach a clipboard image to your draft. Select the attachment to preview it. Remove it with the adjacent ×, or send it with your next message to a model that supports images. The command itself sends nothing. The desktop accepts bitmap images up to 24 megapixels and applies the usual 5 MiB limit to the encoded PNG. **Save and close** can keep unsent attachments on disk in your profile.

To add a file already in your workspace, enter [`/image "photos/first test.jpg"`](ImageAttachments.md) on its own line. Inspect the preview and send the draft separately.

## Read a public web page across turns

Use [`/browser connect`](ReaderTransport.md) to keep up to eight public HTTPS pages in memory for this private chat. Review the address, then check the exact text and links you want to send to the model. Select **Disconnect** to clear the pages and stop any attached turn. Shared snapshots remain in the transcript. The reader cannot use signed-in tabs.

## Processing speed

Type `/fast` or choose **Processing speed** in the command center to [review an optional service tier](FastMode.md) for direct messages in the current private chat. A faster tier can increase provider charges. Select **Normal** or type `/fast off` to clear it.

## Codex account and chat

Type `/codex` in an idle private chat or use **Ctrl+K → Codex account and chat**. [Check requirements](Codex.md) and [sign in and open a fresh text chat](DesktopCodex.md) on Linux. Each launch requires your review. Close the thread to return to a saved transcript. Switching to your usual provider requires a separate decision about sharing that history.

## Local GGUF files

Type `/local` in a chat on this device or choose **Settings → Model → Open a GGUF file**. On first use, the same action is under **Set up a model → Local server**. Use **Browse** to select a standalone model file and choose **Inspect file**. Inspection reads the GGUF metadata and tensor table. You can experiment with a smaller context and inspect again without starting an executable.

Choose [**Model library…**](ModelCatalog.md#in-the-desktop-app) to compare seven builds against your machine’s memory or reopen a profile copy. Use **Copy to profile…** to review and save a file for later. Copying does not start a server.

For public models, [**Hugging Face…**](DesktopModelHub.md) opens a separate browser. **Find online…** fills in the selected catalog repository. Review each online request, including the build's filenames, sizes and checksums before a download. Starting a model is a separate choice.

For a numbered set, select [**Assemble parts…**](DesktopModelAssembly.md) and choose the first file. Scroll through the paths and hashes before approving the new profile copy. In **Model library… → Profile copies**, **Verify copy** checks the entire file. A launch checks that digest again before approval.

![Desktop inspection of a synthetic GGUF model](images/gguf-inspection.png)

On Linux, choose a trusted `llama-server` executable and select **Review launch**. Check the paths, executable digest, token limits and memory estimate. **Launch once** runs the selected program with your user permissions. A successful authenticated test generation opens a separate chat. A cancel or a failed check leaves your draft in its original conversation.

- Use plain text. File references stay literal. This chat has no tools, project, attached files, scheduled continuation or provider fallback.
- **Stop** interrupts an answer. **Stop model** ends the server process. If you navigate elsewhere, choose **GGUF ON** to return to the running chat.
- The transcript stays in this profile. A new launch starts a new conversation. Sending saved history to a configured provider requires an explicit destination choice first.
- The application checks one CPU process at a time per host. A launch needs Linux process and socket information. On other platforms, inspect a file or connect to a running local service using the provider settings.

See [local model limits and terminal usage](LocalTerminal.md) for supported formats, memory estimates, process checks and cancellation.

## Appearance

Open **Settings → Behavior → Appearance** or enter `/theme`. Preview a palette, choose an accent or enter its six-digit hex value, change the artwork or remove it, and adjust the font and chat text size. Apply the preview, then save Settings. Cancelling restores the previous appearance. Some palettes have only a dark version. Enter `/skin solarized` to start from a particular palette.

![Appearance settings with the Classic Hermes palette selected](images/appearance.png)

Use **Settings → Behavior → Reading settings** for [chat text size and session list density](ReadingSettings.md). Press **Ctrl+plus**, **Ctrl+minus** or **Ctrl+0** to enlarge, reduce or reset chat text.

## Background work

Use `/activity` to see the task list for the current conversation. `/goal` opens an editor for a standing objective and a turn limit. Add a [completion contract](DesktopGoalContract.md) there or use `/goal draft TEXT` to ask for a proposal. `/loop` opens a recurring check with an interval and an optional stop condition. Each run needs your approval. The desktop shows progress above the composer. Use **Manage goal**, **Manage loop** or **Stop** to pause. See [goals and recurring checks](Goals.md) for costs, stopping rules and recovery.

Use `/agents` or `/tasks` to [inspect subagents](Subagents.md), send a correction to one worker or stop it while the others continue. **Activity → Subagent activity** opens the same view.

Select **Settings → Behavior → Show Hermes in the system tray** to add a menu on desktops that support it. Use the menu to bring Hermes forward, minimize it, start a new chat, open the local routine inbox or quit. Minimizing keeps the application running and leaves the taskbar or Dock entry available. Closing the main window still exits. An open dialog takes priority over tray actions.

An accent dot on an inactive tab means a direct chat turn ended while you were elsewhere. Open that tab to clear the dot. The tray tooltip reports counts without showing conversation titles or messages. The tray preference belongs to the current profile on this device.

## Independent tasks and reviews

Start a task with `/bg Measure which tests cover cold startup`. Use `/review Check the claim about startup time` to give an independent reviewer up to ten recent saved messages. A draft, an answer still arriving, hidden reasoning, raw tool logs and attachments stay outside this context. You can start either command during a reply.

Check the model, endpoint, access and exact task or review evidence before approving. The private worker can only read and search the selected project, or use no tools in Chat mode. It can use up to six model requests and 16 file operations in five minutes. File contents may leave the device and provider charges may apply. Its finding stays separate from the conversation.

![One background result alongside the finished reply and queued follow-up](images/background-result.png)

Open **Background tasks** with `/bg` or `/bg --list`. Choose **View result**, **Copy result** or **Stop task**. A foreground **Stop** leaves independent tasks alone. Switch chats as needed. To stop a private task, open its original chat in any local client using the same profile. Finish or stop private tasks before switching agents or connections. Closing the app stops private work. An interrupted task never restarts by itself.

An original Hermes gateway may run commands, edit files, save another chat and show the result to other viewers. **Stop waiting** leaves that owner in control. A native owner requires `--allow-background` and an approved workspace. Its answer goes only to the requesting connection. Connected lists are temporary. See [private and gateway controls](TerminalBackground.md) for mode differences.

## Find commands and check the local version

Use `/help` or `/?` for [command help](CommandHelp.md). Try `/help /q` to find the queue controls. Press **Ctrl+K** and choose **Browse slash commands** to search without disturbing a draft. The guide contains no actions that can run a command.

Press **Ctrl+K** or type `/palette`. Add a few letters to filter action titles, such as `/palette About`. Choose **About Hermes** or type `/v` for the application and runtime versions.

**Local diagnostics** or `/debug` opens a [local summary](Diagnostics.md) you can review before copying. It omits paths, credentials, names, chat contents and logs. A connected chat also omits settings. There is no upload action.

![Local diagnostic report limited to version information, categories and counts](images/local-diagnostics.png)

### Message times and status information

Type `/ts off` to hide the times below messages or `/ts on` to show them. Both panes update. New private profiles show times here and omit them in the [terminal](TerminalDisplay.md). An explicit choice in either client applies next time the other opens that profile. A connected chat starts with times on and keeps changes only for the current connection.

Use `/sb off` to hide usage and context at the foot of the window. Status messages, the API and local model indicators and the pause control stay visible. Use `/sb on` to bring the counters back or `/sb status` to check. The command center also has actions for message times and usage.

## Check a private profile

Open the command center with **Ctrl+K** or enter a command in an idle private chat.

- [`/platforms`](Platforms.md) shows active messaging connections. Review the adapter and the running host before pausing or resuming retries.
- [`/plugins`](PluginInventory.md) lists installed user plugins. Choose a different Hermes home to inspect a Python profile without loading any plugin code.
- [`/billing` and `/billing plan`](Billing.md) read the balance and subscription on the signed-in Nous account. Neither command makes purchases.

## Manage queued messages

Type `/q` during a turn to see the next messages. `/q Explain the tests` adds a separate turn. To guide the current turn use `/s Focus on the tests` instead. `/stop` cancels the active reply and keeps queued private messages on hold. Type `/q hold` to finish the active reply and hold the rest.

Use `/q edit 2 Explain the release process`, `/q move 2 1` or `/q rm 2` to change a waiting message. Numbering starts at 1. Changes to a private queue hold the remaining messages until you review the order, model and provider with `/q drain`. Editing plain text keeps approved file excerpts and attachments. A new workspace reference requires a new preview. If another window changes the order, open `/q` again before editing by number.

![Reviewing held messages with an approved file excerpt](images/queue-commands.png)

Native owners support ordered edits with server checks. An original main owner can move an edited message to the tail. Controls are limited to what that owner can safely apply. See the [command comparison](CommandParity.md#queue-input) for details.

## Recover a lost gateway turn

When a gateway restarts during a turn, open the original connected chat. **Review lost turns**, `/q` and `/discard` list the affected inputs. Each ID identifies work the owner previously accepted. A correction can share an execution with the original prompt.

![One lost execution with two inputs and a held follower](images/discard-list.png)

Use **Review** or type `/discard ADMISSION_ID`. Check the gateway profile, owner, session, affected inputs and waiting list. A tool may already have made changes. Verify those effects separately. **Resolve once** accepts a stored outcome or marks the whole execution interrupted. It never submits the original inputs again. The original Python gateway **may start waiting messages immediately**. An explicitly held native queue stays held.

![Review of one affected generation and the work waiting behind it](images/discard-review.png)

If verification fails, **Check receipt** or `/discard` checks the original decision. Keep this window and connection open. Unconfirmed decisions are never repeated automatically. If the owner still reports the execution as unknown, review it again before taking action. [Protocol and limits](GatewayDiscard.md) explain why some older or incomplete records stay blocked.

## Plan project work

In a private project, enter `/plan Add a terminal command to export notes`. Omit the task to plan from recent conversation text. The selected model can read and search project files. Charges count toward this chat. The planner gets no command runner, background workers, plugins, write tools or automatic fallback. It can ask a clarifying question instead of proposing a file.

Review the destination and full Markdown. **Save plan** creates a new file under `.hermes/plans/`. **Preview only** leaves the project unchanged. In **Read only** mode you get a preview directly. Copy the Markdown before closing the panel if you want to keep an unsaved plan. The proposal stays out of the parent conversation, its task list and its file history. Use `/activity` for the task list and [`/diff` for local changes](GitChanges.md). See the [terminal guide](TerminalPlan.md) for the corresponding workflow.

![Review of the destination and generated Markdown](images/plan-approval.png)

## Inspect and create Git worktrees

In an idle private chat, choose the project root and type `/worktree`. **Audit** checks local changes in one checkout. Reviewing another checkout can require a second permission. A registration alone says nothing about edits in that folder.

![Registered checkouts and their audit actions](images/worktree-list.png)

Use **New worktree** or `/worktree new review-1` with Files enabled and Ask access. Review the paths, local HEAD and file manifest before you choose **Create worktree**. Only committed files are copied. The new checkout stays detached and locked under `.worktrees/review-1`. Git may show `.worktrees/` as untracked. Use **Copy path** to select the new folder in a separate chat. This chat keeps its original workspace. [Creation limits and recovery](Worktrees.md) explain what to check if a write is interrupted.

![A one-time review of the paths and files to create](images/worktree-create.png)

## Create or update project instructions

In a private chat with a local project, enter `/init` or `/init Include the Release build and test commands`. Inspect the provider, project and any existing `AGENTS.md` before authorizing a read-only scan. Hermes must read or search the project successfully before proposing instructions. Verify the proposed commands yourself.

![Changes and proposed project guidance before saving](images/guidance-review.png)

In Ask mode, **Save AGENTS.md** writes the displayed proposal only if the previous file still matches. **Preview only** leaves the file untouched. Human guidance outside the marked section stays in place. Start a new chat in this project with project instructions enabled to use the saved guidance. An existing chat can retain the earlier instructions until a context refresh. See [file boundaries](TerminalInit.md#file-boundaries) for the size limit and conflict behavior.

## Compare model answers

Type `/moa setup` or choose **Mixture of Agents** from the command center in an idle private chat. Set up two or three advisors and one aggregator. **Review preset** shows exactly what will be saved. No model is contacted during setup.

![A third advisor enabled with the aggregator tab selected](images/mixture-models.png)

Type `/moa What should we verify before a release?` to review the question and all advisor destinations. Only the question goes to the advisors. Check the estimated charges before choosing **Ask advisors**.

![Question, destinations, output limits and the first approval](images/mixture-advisors.png)

Read each reply on its own tab. **Ask aggregator** sends the question and all these replies to the selected model. Its exact outgoing messages and cost estimate appear below. **Cancel** at this step keeps the advisor requests in usage and leaves the conversation unchanged.

![The second approval includes individual advisor answers and the destination](images/mixture-aggregator.png)

On success, the combined answer and your question become part of this chat. The next ordinary message uses your regular provider and can share that history. Type `/moa status` to inspect [receipts](MixtureReceipts.md), or `/moa clear` to review removal of the local preset. Read the [limits and privacy details](Mixture.md) before sharing sensitive text.

## Ask a side question

In a saved direct chat, type `/btw Which build configuration did we choose?` or select **Activity → Ask a side question**. You can also use `/btw` alone to open an empty editor. The panel can answer while the main turn continues. A separate model request can incur charges. Use **Cancel question** or `/btw --cancel` to stop waiting without interrupting the main turn. Use `/stop` to interrupt the main turn itself.

![Side answer beside an active conversation and a queued prompt](images/side-question.png)

On this device, the panel uses the chat's reviewed provider. The model receives a limited snapshot of recent saved user and assistant messages. It receives no tools, unsent drafts, hidden prompts, raw tool results, reasoning, file attachments or streaming fragments. Avoid asking about uncommitted changes or output you have only seen in a tool card. A local GGUF session has one generation slot and cannot answer side questions. Pausing holds new side requests.

The native client keeps the exchange out of saved messages. Usage counts towards the parent. Copy anything you need before closing the panel or switching chats. A native WebSocket server directs the answer to the requesting tab. Other gateways can broadcast the exchange to viewers of the same chat. For those owners, review the question and choose **Ask on gateway**. Closing a panel stops waiting, and a remote provider can still finish. Reconnection never resends a question.

## Pause new work

Select the pause icon in the bottom right, or use **Ctrl+K → Pause or resume local work**. Choose this agent or all agents in the current Hermes home. Only your local clients see the optional note. Keep secrets out of it. A **Paused** indicator stays visible while either pause applies.

![Choose the scope and add an optional local note](images/pause-work.png)

Type `/pause` or `/pause Reviewing changes` in a private chat, including while a reply is streaming. Use `/pause status` to review and `/pause off` to clear only the current profile’s pause. Type `//pause` to send literal text. You can also use [the terminal](TerminalPause.md) when a dialog is open.

An admitted turn may finish, including tools and permission prompts. Use **Stop** to interrupt it. New messages stay in the composer. Queued work, loops and goals held by the pause require a separate review. Scheduled routines can run on their next check once both pauses are clear. A connected gateway has its own operator. Select **Held** in a group chat to inspect the exact waiting messages before allowing the group to continue.

## Input during replies

Choose [`/busy queue`, `/busy steer` or `/busy interrupt`](BusyInput.md) at the idle private prompt. The new hint shows which key submits a fresh line during a reply. Interrupt keeps that line as a draft. Review any held queue before sending again. Enter `/busy default` to return to the original controls.

Use [`/verbose focus`](ToolProgress.md) to hide intermediate tool activity. You still see decisions, warnings and usage. Repeat to restore the previous level.

## Files and permissions

| Selection | What the agent can do |
| --- | --- |
| **Chat only** | Respond using the conversation, profile instructions and explicit attachments without tool calls. |
| **Read only** | Use eligible read tools, inspect the selected project, browse skills and follow a plan. Project instructions and saved context can reach the model. |
| **Ask before changes** | Also request operations such as edits, shell commands, delegation or external connections. Read the approval each time. |

**Settings → Tools** can narrow the available groups. `/tools` previews the interactive selection locally. [`/toolsets`](ToolControls.md) lists the groups. Try `/tools disable terminal` to see exactly what a change would affect. `/mcp` and `/reload` inspect local configuration without starting a server. Use [`/mcp manage`](DesktopMcpPicker.md) to enable or disable one server, or approve discovery and review a selection of tools for future turns. Toggling a tool group does not scrub earlier transcript content. Start a new conversation after changing which instructions, memories or skills may be included.

**Offer tools through search** lets the model look up enabled board and MCP tools by name instead of sending every schema in each request. The model can search the current list, inspect a schema and call one matching tool. Approval still shows the underlying action. The list is rebuilt from the permissions on each turn.

**Desktop controls** lets the agent request a project file preview, show or hide a pane or suggest an appearance change. Each action needs approval in the active local chat. Opening the terminal pane runs no command. The preview status action reports which preview is visible and does not capture the screen. Theme proposals still open the picker for your review.

The right rail opens the file browser, command runner, Git changes, web sources, activity, memory and find panel. These are operator actions. The shield controls the model's access. Preview an image before attaching it or use **Attach excerpt** to share a text selection from the file viewer. The Git and command panels require your approval. The latter runs one command at a time. Local execution uses your account privileges. [Docker or SSH](../src/Hermes.Tools/README.md) can route shell commands elsewhere. The project file tools still operate locally.

![File edit awaiting a decision](images/approval.png)

`/checkpoints` or `/rollback` lists recent file-tool edits in this live session. `/rollback 1` proposes restoring the latest one. A replacement file, intervening hand edit or unavailable workspace blocks restoration. Review the diff again. Checkpoints are temporary and do not cover shell commands, Python programs or changes made by other applications. Keep important work under version control.

Use `/file-history` or `/file-history src/App.cs` to inspect the differences for one file. Compare the earlier and later versions or save an older revision to a **new** project file. Review the approval before writing. If the file changed independently, Hermes can block a restore to protect your edits.

To keep a version after restart, choose **Keep…** before the live checkpoint goes away. This stores a **plaintext copy** in the private profile. Open the same chat and type `/retained` to compare it, save a new file or forget the copy. [Limits, privacy and deletion](FileRecovery.md) apply even to archived chats.

## Compose a longer prompt

Press **Ctrl+E** to edit the current composer in a larger window. Or type `/prompt Explain the failure` or `/compose`. **Use draft** returns to the composer without sending. **Send now** follows the regular checks for local files and model access. If another turn is running, use the draft option. Attached files stay with the chat.

![An editable multiline prompt with separate draft and send actions](images/compose-prompt.png)

A leading slash is literal inside this editor. An extra slash in the composer protects the saved draft against command interpretation. If another client saved different text during editing, choose **Compare drafts** and select the version to keep. Resolving a conflict never sends the prompt. See [the terminal editor](TerminalComposer.md) for the corresponding external-editor workflow.

## Name and resume chats

Use `/new Release planning` to start a named private chat. `/title` opens the rename dialog and `/title Publish checklist` applies the new title. `/branch Test on Linux` creates a named copy with the same project and saved messages. `/fork` is an alias. A branch starts without its parent's pending messages or ongoing work. Local chats already stay in this application, so `--here` has no further effect.

Use `/resume` to browse active chats or `/resume search startup` to narrow the results. Open a row or close the list and enter `/resume 2` to select its second row. Numbers use the displayed order. If a selected row changed, refresh the list. `/resume Release planning` and `/resume ID` also work. A restored chat keeps its own draft and project. Check the provider before continuing.

![Opening a private conversation by its displayed number](images/resume-chats.png)

A connected chat uses the current gateway’s list and permissions. An original Hermes gateway may reopen an existing conversation when given a name. The desktop asks before using this operation. A native owner supports exclusive named creation. No prompt is sent by selecting a chat.

## Manage archived history

Type `/autoprune` in an idle local chat to check the profile’s free space, policy and estimate. **Off** keeps history and stops reminders. **Later** hides low-space reminders for seven days, leaving any existing approval active.

![Free space and the current history policy in a private profile](images/retention-status.png)

Select **On** to read the permanent deletion terms. You can cancel without saving. Confirming starts a new eligibility window. Only private chats you explicitly archive afterward can qualify. Opening one on the desktop restarts its 90 days of inactivity. A pinned chat stays protected.

![Review of the scope and timing of automatic history deletion](images/retention-review.png)

A due check runs before you can type on an ordinary launch. Opening a specific chat, switching profiles or reviewing this policy never runs a cleanup. [History safeguards](Retention.md) explains why older databases, restored backups, active work and linked conversations stay protected.

## Combine skills in one command

Type `/bundles` in an idle private chat or open **Skills → Skill bundles**. To narrow the list, type part of a name, description or skill in the search field.

1. Choose **New bundle**. Give it a name and add up to 16 skills in the order you want them read. Use the picker or enter one skill per line. You can include an extra instruction.
2. Select **Review changes**. Check the command, filename and complete YAML, then choose **Save bundle**. Use **Edit → Remove** to remove a shortcut while keeping all its guides.
3. Choose **Insert**, add a question and submit. Check the model, endpoint, loaded and skipped guides, then read the exact message. **Send once** sends that text to the provider and saves it in this conversation. Closing the review keeps your draft.

![Two installed guides and one missing member in a bundle](images/skill-bundles.png)

A bundle takes precedence over an ordinary skill with the same shortcut. Use **Reload** after editing files in another program. If a guide or destination changes during review, start a fresh review. Keep attachments and queues separate. See [Skill bundles](SkillBundles.md) for aliases, backup details and examples.

## Review inactive skills

Type `/curator`, use **Skills → Curator** or choose **Skill curator** in the command center. The status shows each guide’s last recorded activity and any protection. **Pin** keeps an eligible guide in the library. **Pause** blocks archiving and still lets you restore a guide.

![A local report guide ready for review alongside protected packaged guides](images/skill-curator.png)

Agent-created guides become stale after 14 days of inactivity. At 30 days, choose **Archive** to inspect both paths, file sizes and hashes for the complete package. Confirm once for this move. **Show archives → Restore** brings it back to its original category if the destination is still free. No model is involved. For an interrupted move, read the [curator recovery guide](Curator.md).

## Review memory and skill proposals

Choose **Memory → Proposals** or **Skills → Proposals**. You can also use **Ctrl+K → Review memory proposals** or **Review skill proposals**. The first view shows when and where each suggestion was made. Open **Review** to see its text.

1. Choose **Review later** for memory or skills and confirm. These are separate settings for the current agent. By default you receive live approval requests.
2. Ask the agent to remember something or use `/learn` on a completed chat. Staged suggestions are private. They do not update a file or become part of the library until you apply them.
3. Use `/memory pending` or `/skills pending`. Open a row to compare each file’s original contents with its proposed replacement. Check any additional pages. A skill archive moves the entire listed folder to the profile trash.
4. Choose **Apply change**, **Reject** or **Cancel**. Cancel leaves the proposal waiting. A conflicting file change requires a fresh proposal. If publishing was interrupted, check the files before dismissing the record. Dismissal leaves any completed edits in place.

![Reviewing a proposed change to agent notes](images/memory-proposal.png)

Switching back to live approval leaves pending suggestions available for review. Your direct edits in **Memory** and **Skills** still save normally. Ask mode and the matching toolset are required to apply agent edits. See [terminal commands](TerminalWrites.md), [storage and recovery](WriteInboxStorage.md) and [skill restrictions](SkillProposals.md).

## Schedule a routine from a template

Open **Routines → Templates** or type `/blueprint` in an idle private chat. Search the catalog, select **Set up** and change the fields. Each unavailable template explains the connection or history it requires. A command such as `/bp custom-reminder what="Review the release notes" time=17:30 recurrence=weekdays` opens the same editable form.

![Searching the routine template catalog](images/blueprint-catalog.png)

Choose **Review schedule**. Check the time zone, next three runs, prompt, model and recipient. **Create routine** stores the routine locally. To send a report elsewhere, enter an exact [report alias](Routines.md#deliver-a-report) and verify the address before choosing **Schedule delivery**. A private chat has no messaging origin. Keep `local` for inbox-only results.

### Review suggested routines

Open **Routines → Suggestions** or enter `/suggestions`. **Starter catalog** offers four proposals without calling the model. The daily greeting can use its local fallback. The other starters show which connected sources are missing. Review and approve a suggestion separately to schedule it.

![Reviewing the starter suggestions and their availability](images/automation-suggestions.png)

After a private file report, **From this chat** asks to send a [limited excerpt](RepeatTask.md) for a one-time evaluation. Check the request, filenames and answer excerpt for private information. The answer can quote file contents. Review the proposed schedule separately before saving it. Saving a suggestion leaves it pending until you decide to schedule it.

Use `/suggest dismiss 2` to dismiss the second displayed proposal or choose **Dismiss** on the row. A stale selection never switches to a different proposal. [Clearing accepted records](RoutineSuggestions.md) leaves scheduled jobs intact.

## Save a transcript

Enter `/save` to choose a format and a new filename. Use `/save html "release notes.html" redact` for an offline HTML file or `/save md` for a Markdown file in the profile's `sessions/saved` folder. A relative filename uses the selected local project. Existing files are protected.

![Review the exact destination, omitted data and transcript text](images/transcript-preview.png)

The preview includes saved user and assistant text. Review it for private information even with extra credential scanning enabled. The JSON transcript leaves out system instructions, private reasoning, tool contents, attachments and unsent drafts. For a full private copy use **Export JSON backup** from the chat menu. Connected chats cannot save through the private profile.

## Conversations, tabs and drafts

Choose **Chat actions → Chat color** for a saved private chat. A chat with no color of its own follows the most specific matching [project color](ChatColors.md). These marks are independent of **NEW** and **Review**.

When a background chat asks for permission or clarification, choose **Review** on its tab. **Needs input** in the header goes to the oldest [waiting request](PendingRequests.md), even if you closed that tab. Check the chat name and the exact operation. Switching to the chat grants no permission.

**NEW** marks a private chat with a [completed reply you haven’t viewed](Unread.md). Read the latest reply in the foreground or choose **Mark read** in Chat actions. **Mark all private chats read…** includes chats outside the current filter and preserves replies that arrive during review.

Use **Ctrl+Shift+T** to [reopen a closed private tab](TabRecovery.md). For an archive, choose **Undo** in the notice or **Undo a recent archive** in the command center. With focus in a text box, **Ctrl+Z** continues to edit text. Reopening loads the current draft. It cannot restore a previous permission or restart a task.

Long conversations open at the latest page. Select **Earlier** to read further back. The initial local page is limited to 80 messages and 3 MiB of stored fields. For a very large local message, use **Load full message** before editing or copying. The model still gets its own [active context](Context.md). Display pages never trim a conversation on disk.

**Find in chat** searches saved local user, assistant and tool messages, including older pages. A match can open a separate window of history inside the conversation. Use **Earlier**, **Newer** and **Back to latest** to navigate. Incoming replies continue in the live transcript. A connected search includes the messages loaded from that gateway.

![An older local search result with navigation back to the live chat](images/history-search.png)

If another local client owns a turn, each visible pane follows newly committed messages, tool receipts and usage. You can still compose while the owner handles live tokens and approvals. Sending becomes available once the owner releases the chat. The plan in **Chat activity** survives restarts, branching and changes to tool permissions. Background commands belong to the window that started them.

To watch the next reply while it’s being generated, use `/live share` in the original window and `/live watch` in the other one. **Keep the invitation out of chat.** Enter it only in the masked field. Both clients must already have access to this same private conversation on the same device. The [live reply guide](LiveReply.md) covers the time limit, restrictions and what the preview may reveal. Choose **Disconnect** to stop viewing without stopping the answer.

If another window saved different text, choose **Compare drafts** to keep your version or use the saved text. A second change during comparison asks you to review again. If a chat disappears while you have a draft, **Recover draft** moves just the unsent text and attachments to a new private chat.

![Review two versions of an unsent draft](images/draft-conflict.png)

- Use the conversation menu to pin, rename, branch, export, archive or remove a chat. Archived conversations can be restored. **Edit in a new branch** starts a copy before the selected prompt. `/retry` resends the last prompt in a new branch and may incur a separate charge.
- Open a second local conversation with **Split chats**. Each pane has its own composer and streaming turn. Selecting a pane changes the active tools and shortcuts. Narrowing the window collapses the split and preserves the conversations in tabs.
- Use **Chat activity** for the current plan and background jobs. **Stop** requests cancellation. A server may have received the request already. Type a correction during a turn and press **Ctrl+G**. Local steering is recorded between model or tool steps. If the turn ends first, the text stays in the composer.
- To schedule a separate follow-up in a local chat, type a message during a turn and choose **Queue → Queue draft as a new turn**. Up to 12 messages and their attachments are stored in the profile. Use **Review saved queue** to edit, reorder or remove them. Stopping, closing or restarting holds unsent turns. Review the destination and choose **Resume queue** to continue. Only delivered messages appear in chat search and exports.
- Local text drafts are saved when navigating or closing. Before leaving unsent attachments or connected drafts, Hermes offers to keep editing, save locally or discard. Local drafts and their attachments are unencrypted. Reopen the same profile, connection and chat to recover a saved input.
- Search titles and transcripts from the sidebar. Use `/recall` for [filtered cross-chat recall](History.md). `/compress` reduces the context sent to future calls while retaining the stored transcript. [`/status` and `/usage`](SessionReports.md) show details and recorded usage for this conversation. Open **Token usage** for the whole profile.
- Open `/context` to check how instructions, tools and messages use your model’s budget. `/compress --preview --keep 3` previews a cut while retaining the three newest user exchanges. `/insights 14` shows two weeks of local activity by UTC day and hour.

![Side-by-side local conversations](images/split.png)

## Return to an earlier prompt

To [reuse a question](InputHistory.md) in this chat, press **Up** in the empty composer or **Alt+Up** over a draft. Edit and send a plain question, or use **Esc** to return. Your original draft and its attachments stay separate. Use the rewind controls below when you want to start from an earlier point in the conversation.

Use **Esc twice** in an idle chat or type `/rewind` to choose a prompt. The picker covers the saved conversation, including prompts outside the current page. It skips automatic goal and loop messages. Prompt numbers start at 1. The newest prompt appears first.

![Choosing an earlier prompt in a desktop chat](images/prompt-history.png)

| Command | Private chat behavior |
| --- | --- |
| `/undo` or `/undo 2` | Reopen the most recent prompt or count back two prompts. A count larger than the history selects the first. |
| `/rewind 2` | Edit the second prompt from the beginning. Cancel to leave the chat untouched. |
| `/rewind fork 2` | Open the second prompt directly in a new branch. |
| `/retry` | Repeat the last saved prompt in a branch. Reusing an attached workspace snapshot needs a fresh review. |
| `/rollback` | Inspect a file checkpoint. Conversation commands never reverse filesystem changes. |

The branch includes the messages before your selection. The original conversation, draft and attachments stay in place. The selected prompt and its saved attachments appear in the new composer. Editable file references use a fresh preview on the next send. The extra leading slash in a restored `//command` makes it ordinary text. Remove the first slash only if you mean to run a command.

![Editing a prompt without sending](images/rewind-editor.png)

**Connected chats** use their owner's shared history. Finish active turns and clear your draft and attachments first. Review the selected text and the number of turns before confirming. Rewind removes the selected prompt and later turns for everyone. Only intact text prompts are eligible. The picker lists up to 200 recent eligible prompts. A numbered undo beyond the available history is refused. Use **Branch from here** on an earlier reply to preserve the shared conversation.

![Confirmation before changing gateway history](images/gateway-rewind.png)

An interrupted rewind may already have taken effect. Reconnect to the same gateway in this window and use `/undo` to check the retained request. Once the gateway confirms the change, Hermes puts the prompt in the composer. Connected `/retry` asks separately before sending it again. A new process has no retained request. After a restart, inspect the transcript before asking for another rewind.

## Attachments, speech and images

For specific project text, type `@file:` or `@folder:`. Tab accepts a path suggestion. A range like `@file:src/Program.cs:4-15` includes only those lines. Review the [workspace snapshot](WorkspaceReferences.md) before sending or queuing. Expand **Workspace snapshot** in the transcript to see the saved contents. **Edit in a new branch** starts from the original question for a fresh read. `/retry` asks to reuse the saved copy even if the file no longer exists.

![Workspace review showing the destination and selected lines](images/workspace-preview.png)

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
| `/moa`, `/moa QUESTION` | [Compare independent replies](#compare-model-answers) and review a combined answer. |
| `/bundles [FILTER]`, `/bundle` | [Manage and insert ordered skill bundles](#combine-skills-in-one-command) in a private chat. |
| `/autoprune`, `/autoprune status` | [Review automatic deletion and low-disk reminders](#manage-archived-history). |
| `/curator`, `/curator list-archived` | [Inspect inactivity, pins and reversible archives](#review-inactive-skills). |
| `/memory pending`, `/skills pending` | [Compare proposed edits](#review-memory-and-skill-proposals) and decide each one. |
| `/learn` | Review suggestions for [memory and skills](Learning.md). Model calls and writes need separate decisions. |
| `/journey` | Explore your [Star Map](Starmap.md) of skill activity. Choose whether to show memory notes. |
| `/backup` and `/restore` | Preview an [unencrypted local archive](Backup.md) or restore it as a new profile. Saved gateway drafts are excluded. |
| `/kanban` | Create and link [tasks](Board.md). Choose whether to run a ready task and review its result. |
| `/cron` | Review [routines](Routines.md). Enabled routines run while the desktop scheduler is open. Check the missed-run preference before switching profiles. |
| `/blueprint`, `/bp` | [Choose a template](#schedule-a-routine-from-a-template), fill the fields and review the schedule. |
| `/suggestions`, `/suggest` | [Review pending proposals](#review-suggested-routines), load starters or suggest a repeat from a completed file task. |
| `/inbox` | Filter routine reports, mark them read or unread, and open the linked conversation when available. |
| `/api` or `/webhooks` | Configure the authenticated [loopback API](Server.md) and [incoming webhooks](Webhooks.md). Preview events locally before enabling a route. |
| `/sethome`, `/handoff` | [Review a Telegram destination or a short continuation note](Transfers.md) for a private chat. A request to read the note discloses it before acceptance. |
| `/messaging` | Start or stop configured [messaging adapters](Messaging.md). Each sender and thread has an isolated chat route. |

A separate subagent model can be configured in **Settings → Subagents**. Subagents receive their individual task and permitted read access. **Connections** configures web, MCP and [A2A peers](A2A.md). [Python execution](Code.md) requires an explicit interpreter, local project, Terminal tools and approval.

## Connect to a gateway

Use `/controls` or **Activity** to inspect [gateway-owned goals, loops and heartbeats](Goals.md#connected-conversations). Check the displayed owner and task before making a change. Supporting owners can also supply earlier pages while the current reply streams.

![Connected session controls](images/gateway-controls.png)

Open **Chat activity** or enter `/activity` to follow the connected chat’s plan. The **Gateway inbox** (`/inbox`) shows available scheduled deliveries for that connection. Search or filter recent entries, open a linked chat or mark an entry read or unread. Other viewers see the changed status. A workspace-only native gateway does not expose a job inbox. Return to this device to read your personal routines.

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
| Ctrl+E | Edit a prompt in a larger window |
| Ctrl+K or Ctrl+Comma | Open the command center or settings |
| Ctrl+N, Alt+N or Ctrl+T | New chat |
| Ctrl+Tab, Ctrl+Shift+Tab, Ctrl+W | Next tab, previous tab, close tab |
| Ctrl+Shift+T | Reopen the latest closed private tab outside an editor |
| Ctrl+Z | Undo a recent archive outside an editor |
| Ctrl+plus, Ctrl+minus, Ctrl+0 | Increase, decrease or reset chat text size |
| Alt+Up, Alt+Down, Esc | Browse sent questions or return to the unsent draft |
| Ctrl+Shift+S | Split or keep the focused chat |
| Ctrl+B, Ctrl+L | Toggle the conversation list or focus the composer |
| Ctrl+F, Ctrl+Shift+F, Ctrl+Shift+H | Find in the current chat, search history or recall excerpts |
| Ctrl+O, Ctrl+Shift+V | Choose a project or paste a clipboard image |
| Shift+Enter, Ctrl+Enter | Insert a line break or send |
| Ctrl+G, Esc | Steer a running turn, or dismiss the active panel before stopping a turn |
| Esc twice | Choose an earlier prompt in an idle chat |

## Start with a chosen profile

```sh
./desktop/Hermes.Desktop --home /path/to/data --profile research --new --workspace /path/to/project
./desktop/Hermes.Desktop --home /path/to/data --profile research --session SESSION_ID
./cli/hermes-dotnet desktop --dry-run --json
```

`--workspace DIR` and `--model ID` imply a fresh composer. An existing session keeps its model and project. The launcher sends no prompt. For development runs from source use `dotnet run --project src/Hermes.Desktop -- --new`. For setup failures check `hermes-dotnet doctor` under the same home and profile.

# Hermes terminal client

The terminal client and Avalonia desktop app share the native agent host, profiles, model routes and SQLite conversations. The client also connects to a running Hermes gateway. Run it from the repository root with the .NET 11 SDK.

```sh
dotnet run --project src/Hermes.Cli -- --help
dotnet publish src/Hermes.Cli -c Release -o ./publish/cli
./publish/cli/hermes-dotnet --version
```

Examples below use `hermes-dotnet`. Substitute the published path, `hermes-dotnet.exe` on Windows, or `dotnet run --project src/Hermes.Cli --`. For scripts, use the published command so SDK build messages stay out of JSON output.

[`local search`, `local remote` and `local download`](TerminalModelHub.md) find public Hugging Face models, inspect a repository and save one reviewed build in the selected profile. These commands require an interactive terminal and separate approval for each online operation.

[`local catalog`, `local list` and `local stage`](ModelCatalog.md) compare published builds, list profile copies and import an existing file offline. [`local merge FIRST_PART` and `local verify FILE`](TerminalModelAssembly.md) assemble numbered sets and verify profile copies. Use [`local inspect` and `local chat`](LocalTerminal.md) for a GGUF file and a trusted local `llama-server` executable. This separate text-only chat leaves file references literal and disables provider fallback.

For a trusted installed Codex binary on Linux, [`codex status`, `login`, `chat` and `logout`](TerminalCodex.md) run in an attended terminal. Check the [private profile and isolation requirements](Codex.md) first.

## Open Hermes Desktop

The `desktop` command opens the Avalonia app. `gui` is an alias. Published installations need adjacent `cli` and `desktop` directories. For a source build, build both projects in the same configuration and for the same runtime.

```sh
dotnet build src/Hermes.Desktop
dotnet run --project src/Hermes.Cli -- desktop --dry-run --json
dotnet publish src/Hermes.Desktop -c Release -o ./publish/desktop
./publish/cli/hermes-dotnet desktop
```

```sh
hermes-dotnet -p research desktop --new --workspace ./project --model MODEL_ID
hermes-dotnet -p research desktop --session SESSION_ID
hermes-dotnet desktop --wait
```

A workspace or model opens a new composer. A saved session keeps its model and workspace. No prompt is sent when the window opens. Only explicitly supplied options are forwarded. Relative paths resolve from your current directory. The launcher finds the app beside the CLI installation, including a packaged `Hermes.app` on macOS. It does not search the workspace or `PATH`.

Use `--dry-run --json` to see the executable and arguments without launching it or creating a profile. By default the command returns once the process starts. `--wait` waits for it to close and returns its exit code. Interrupting the wait leaves the desktop open.

## Start a conversation

With an Ollama server already running, discover its installed models and select one. Replace `MODEL_ID` with an ID from the list.

```sh
hermes-dotnet models --provider ollama
hermes-dotnet setup --provider ollama --model MODEL_ID
hermes-dotnet doctor
hermes-dotnet chat --workspace .
hermes-dotnet -z "Explain the build steps." --read-only
hermes-dotnet -c -z "Which tests cover those steps?" -Q
```

Running without a command starts interactive chat on a terminal. In a pipeline, the command reads stdin as one prompt. Use `chat -q "question"` to begin an interactive conversation with a question. Use `-z "question"` or `ask "question"` for one turn. A slash at the start of a supplied question is literal. Only lines typed at the interactive prompt are commands.

```sh
hermes-dotnet -z "Summarize these notes" --attach ./notes.md
hermes-dotnet --query-file ./question.md --chat-only --json
printf '%s\n' 'Give three examples' | hermes-dotnet -Q
hermes-dotnet chat -r SESSION_ID --model ALTERNATE_MODEL
hermes-dotnet chat --skills check-build --in ./project
```

Use `--query-file -` to explicitly read stdin. Repeat `--attach` for up to five files. Each image can be up to 5 MiB and must be PNG, JPEG, GIF or WebP. UTF-8 text files can be up to 256 KiB. Enable `--vision` for an image-capable model. Repeat `-s` or `--skills` to include multiple local guides with the first question. To pass an option value that starts with a dash, use `--query=-example`.

### Pause new work

Use `hermes-dotnet pause --reason "Reviewing changes"` to hold new work in the current profile. Check `hermes-dotnet pause status` and lift the pause with `hermes-dotnet resume`. Add `--all` to pause or resume the shared home. See [scope, held prompts and active turns](TerminalPause.md).

### Interactive commands

For a private `chat` session with a selected workspace, type `Review @file:README.md:1-20` or `List @folder:src/`. Use Tab to complete paths. Review the exact excerpt and provider before sending. If you decline, the editor restores your question. In a plain terminal use `/draft`. See [terminal references](TerminalReferences.md) for what stays literal.

| Commands | Effect |
| --- | --- |
| `/prompt [TEXT]`, `/compose [TEXT]` | [Edit a prompt in an external editor](TerminalComposer.md) before approving it for submission. |
| `/save FORMAT [FILENAME] [redact]` | [Preview the exact Markdown, JSON or offline HTML transcript](TerminalSave.md) and create a new file. |
| `/activity` | Read the latest saved task list for this chat, including a plan from a previous session. |
| `/moa`, `/moa QUESTION` | [Configure advisors and review a combined answer](TerminalMixture.md). Both stages can incur charges. |
| `/bg TASK`, `/review [FOCUS]` | [Start a separate task or review](TerminalBackground.md) with its own approval and stop control. |
| `/init [NOTES]` | [Prepare project instructions](TerminalInit.md) and review the exact `AGENTS.md` update. |
| `/plan [TASK]` | [Draft a project plan](TerminalPlan.md) and decide whether to save the Markdown. |
| `/q`, `/q TEXT`, `/q drain` | [Inspect, edit and review](TerminalQueue.md) pending prompts. Leave chat with `/quit` or `/exit`. |
| `/s TEXT`, `/stop` | Guide the current turn or interrupt it and hold pending private messages. |
| `/diff [SCOPE] [--stat] [PATH ...]` | [Compare working, staged, all or session changes](GitChanges.md) on this device. [Review linked worktree access](TerminalDiff.md) for each preview. |
| `/live share`, `/live watch`, `/live status`, `/live stop` | [Share one private reply](TerminalLive.md) with a read-only viewer on the same device. Enter the invitation only in the masked field. |
| `/sethome`, `/handoff` | [Approve or revoke a Telegram destination](Transfers.md), then review a continuation note. A pull discloses the note. |
| `/ts`, `/timestamps`, `/sb`, `/statusbar` | [Message times and status](TerminalDisplay.md), including the busy indicator and battery. |
| `/palette [TEXT]`, `/help [TEXT]`, `/? [TEXT]`, `/redraw` | [Search for a command](TerminalPalette.md), [look up an option or alias](CommandHelp.md) or redraw the current prompt with Ctrl+L. A picker selection stages a command for editing. |
| `/version`, `/v`, `/debug` | [Local version and diagnostic summary](Diagnostics.md). Connected chats omit settings. Nothing is uploaded. |
| `/worktree [list\|audit [ID]\|new NAME\|prune --dry-run]` | [Inspect a local checkout or approve a new one](TerminalWorktrees.md). Creation keeps the current project selected. |
| `/pause [REASON]`, `/pause status`, `/pause off` | Hold, inspect or resume new work on the local profile. |
| `/goal draft TEXT`, `/goal contract [FIELD VALUE]`, `/goal contract clear [FIELD]` | [Review, change or remove contract fields](TerminalGoalContract.md). Sending, saving and running have separate approvals. |
| `/goal`, `/goal set TEXT`, `/goal resume [N]`, `/subgoal add TEXT` | Inspect, save or run a [bounded goal](Goals.md) with optional success criteria. |
| `/loop`, `/loop [INTERVAL] TASK [--times N] [--later] [--until CONDITION]` | View or review [recurring checks](Goals.md#check-for-a-change). Ctrl+C pauses the local timer. |
| `/new [TITLE]`, `/reset [TITLE]`, `/clear` | Start another chat in the same workspace. `/clear` also clears the interactive terminal screen. |
| `/resume`, `/resume search WORDS`, `/resume NAME`, `/resume N` | [Browse saved chats](TerminalSessions.md) or select a specific chat by name, ID or displayed number. |
| `/sessions`, `/history`, `/search WORDS` | List recent sessions, print the current transcript or search messages. |
| `/recall [QUERY]`, `/recall @session:PROFILE/ID [#MESSAGE]` | Find and inspect earlier conversations locally. |
| `/retry` | Resend the last saved user prompt in a separate branch. |
| `/title [NAME]`, `/rename NAME`, `/pin`, `/unpin`, `/branch [--here] [NAME]` | Organize the current conversation or continue in a named copy. |
| `/compact [FOCUS]`, `/compress here [N] [--preview]` | Summarize older messages or estimate a change while keeping recent exchanges. |
| `/status`, `/usage` | [Inspect this conversation](SessionReports.md), its recorded calls, context budget and available cost estimates. |
| `/export [FILE]` | Export history. |
| `/context [all]`, `/ctx [all]` | Estimate the active prompt, tool schemas, output reserve and remaining room. |
| `/insights [N]`, `/insights --days N` | Summarize recent activity and metered requests in this profile. |
| `/undo [N]`, `/rewind [N]`, `/rewind fork N` | [Return to an earlier prompt](TerminalRewind.md). Undo counts from the end. Rewind numbers from the beginning. |
| `/checkpoints`, `/rollback [ID]` | Inspect in-memory file snapshots or ask to restore the most recent or selected edit. |
| `/file-history [PATH]`, `/checkpoint-diff ID PATH`, `/save-version ID PATH --as NEW_PATH` | Review a file change locally or request a new copy of its earlier contents. |
| `/learn [FOCUS]` | Ask the model to review the current conversation and propose reusable lessons. |
| `/memory pending`, `/skills pending` | [Review proposed library changes](TerminalWrites.md) one at a time. Use `approval on` after either command name to hold future proposals. |
| `/blueprint`, `/bp`, `/suggestions`, `/suggest` | [Fill a template or review a suggested routine](TerminalTemplates.md) before scheduling it. |
| `/bundles`, `/bundles show NAME`, `/bundles reload` | [Inspect this profile’s skill bundles](TerminalBundles.md). Type `/NAME` to review the combined prompt. |
| `/autoprune`, `/autoprune on`, `/autoprune off`, `/autoprune later` | [Review the profile’s history policy](TerminalRetention.md). Only an ordinary private interactive launch can run a due check. |
| `/curator`, `/curator run --dry-run`, `/curator list-archived` | [Inspect skill activity and archives](TerminalCurator.md). Review one pin, archive, restore, policy change or recovery at a time. |
| `/journey [--include-memory]` | Show this profile's local learning timeline. |
| `/inbox [RUN_ID]` | Inspect routine results without changing read flags. |
| `/workspace [DIR]` | Display the workspace or begin a new conversation in another directory. |
| `/projects`, `/project ID [DIR]` | List named projects or switch to a fresh conversation in one member folder. |
| `/copy [NUMBER]`, `/paste` | Use the [local clipboard](TerminalClipboard.md) for a saved assistant reply or stage a PNG. Review the attachment before sending. |
| `/fast [MODE]` | [Review processing speed](TerminalFast.md) for direct private turns. Faster tiers may cost more. Use `/fast off` to clear. |
| `/model [ID] [--session]`, `/model reset`, `/model pick` | [Choose a model for this conversation](ModelOptions.md). `/models` lists choices and `/settings` inspects configuration. |
| `/reasoning [LEVEL]`, `/reasoning reset` | Review a [reasoning effort](ModelOptions.md#choose-a-level) for direct messages or clear it. |
| `/busy [MODE]` | Choose [queue, steer, interrupt or default](BusyInput.md) for ordinary input during replies. |
| `/verbose [LEVEL]`, `/verbose focus` | Adjust [tool progress](ToolProgress.md) separately from terminal logging. |
| `/toolsets`, `/tools enable GROUP`, `/tools disable GROUP` | Inspect [tool groups](ToolControls.md) or review a change to the profile for future turns. |
| [`/mcp manage`](TerminalMcpPicker.md) | Review one server switch or inspect eligible tools and save a selection. |
| `/mcp`, `/reload [mcp\|skills]` | Check saved configuration and local inventories without starting servers. |
| `/personality [NAME]` | List built-in reply styles or select one for this conversation. |
| `/skills`, `/skill NAME`, `/tools`, `/memory [user]`, `/cron` | Inspect local resources. A selected skill applies to the next prompt. |
| `/SKILL-NAME [QUESTION]` | Immediately send the selected guide and optional question. A same-named bundle takes precedence and requires review. |
| `/attach PATH`, `/detach` | Attach files to the next prompt or clear pending files. |
| `/help`, `/quit` | Display the command list or exit. |

End an input line with a backslash for a multiline message. On a supported terminal, Alt+Enter also inserts a newline. Up and Down move between lines or recall earlier prompts. Ctrl+P opens the [command picker](TerminalPalette.md) and Ctrl+N recalls the next entry. Tab and Shift+Tab cycle matching slash commands. Ctrl+U clears to the start of the line and Escape clears the draft. History stays in memory and excludes permission answers. Redirected streams use plain line input.

During an interactive native turn, type `/steer TEXT` or press Ctrl+G to open the steering prompt. Press Enter to submit the note. Output resumes after you finish editing. A queue acknowledgement means the host accepted the note for delivery. The subsequent saved-message notice confirms it was added to the conversation. Steering takes effect between model requests and preserves tool call/result pairs. Ctrl+C cancels the active native turn. Press Ctrl+C at the prompt to exit.

Checkpoints cover approved workspace file edits in this session and process. Restoring an older checkpoint rolls back through the selected edit after confirmation. A changed file can prevent restoration. Use version control for durable history. `/learn` requires Ask mode and can incur an additional model call. Automatic review is off by default. To enable it, use `config set auto-review true`.

### Retry and reset

`/retry` copies the conversation up to the last saved user message and sends that message again, including its stored attachments. The CLI switches to the new branch and prints the original session ID. Its earlier answer and tool results remain in the original conversation, even if the retry fails. Pending files and guides wait for the next new prompt. Repeating a turn can incur charges and propose new tool actions. Earlier file changes stay in place. Review any new approval request carefully.

`/reset` and `/new` create a fresh session immediately with a fresh reply style. Staged files and skills stay in this terminal under the earlier private chat. Return with `/resume` and use `/draft` to restore them or `/draft discard` to drop them. Resolve held text before switching. `/clear` also clears the visible screen on a supported terminal. See [drafts, queues and paste](TerminalSessions.md#drafts-queues-and-paste).

### Reply styles and skill shortcuts

`/personality` shows the active style and 14 available presets. Try `/personality teacher` or `/personality concise`. `/personality none`, `default` and `neutral` restore the baseline. The CLI remembers the choice per conversation while it is running. Branches inherit that choice and can change it independently. Style choices leave `SOUL.md`, profile instructions and saved system messages unchanged.

For a guide named `check-build`, type `/check-build Inspect the last build` to submit a turn immediately. Stack up to five guides before the question, for example `/check-build /report-results Summarize the failures`. Tab completes available guide names. Built-in commands take precedence. Use `/skill NAME` to stage a guide with a conflicting name for the next prompt. Guide content is sent as part of your user message and stays in the conversation. Disabling the Skills toolset also disables these shortcuts and `--skills` preloading.

### Local access

Select `--access ask`, `--read-only` or `--chat-only`. The workspace for new tool-enabled conversations defaults to the profile's workspace or the current directory. Use `--workspace DIR` to select it explicitly. A resumed conversation retains its original workspace. Set `--no-project-files` to skip automatic project instructions in a new conversation.

Ask mode offers a one-time approval for sensitive actions on an interactive terminal. Read-only mode still allows local reads. Chat mode offers no tools. Quiet, JSON and redirected-input turns cannot grant approvals. In those turns Ask mode falls back to read-only. The `--yes` flag confirms explicit management commands such as deleting a session. It never approves model tool calls.

The provider receives the active conversation context, including any selected attachments, tool results and relevant workspace instructions. A session can retain previous content when you change its model or access mode. Start a fresh chat for a different trust boundary.

### Review a file edit

After an approved edit, use `/file-history` in the same interactive chat to find the checkpoint ID. Substitute `latest` to select the most recent edit of one file. Use workspace paths as written, including spaces.

```text
/file-history notes/Release plan.md
/checkpoint-diff latest notes/Release plan.md
/checkpoint-diff --before latest notes/Release plan.md
/checkpoint-diff --after latest notes/Release plan.md
/save-version latest notes/Release plan.md --as notes/Earlier plan.md
```

These commands require an interactive terminal, Ask mode and file tools in the original workspace. File text and diffs appear only in the terminal. The commands make no model requests. If the current file no longer matches the recorded edit, the later version may be unavailable.

Saving a copy requires a separate approval even with `--yes`. Choose a new path in the workspace. The original file stays in place. Once saved, the new copy is accessible to workspace tools. A newly created file has no earlier contents. File history lives in memory and expires when the session's tools close.

To recover a previous file across restarts, [retain one version](FileRecovery.md) before the live checkpoint expires. `/retain-version CHECKPOINT_ID PATH` asks before saving a plaintext copy in the current profile. Reopen the same chat and use `/retained`, `/compare-retained ID`, `/save-retained ID --as NEW_PATH` or `/forget-retained ID`. Portable backups omit retained versions. Permanent chat deletion requires forgetting them first.

## Inspect your terminal and profile

| Command | Action |
| --- | --- |
| [`/skin`](TerminalSkins.md) | List the nine terminal palettes. Select one with `/skin slate`. |
| [`/image PATH`](ImageAttachments.md) | Add a static image from the workspace. Send the draft separately. |
| [`/browser connect`](ReaderTransport.md) | Keep approved public pages in memory. Review each result, check `/browser status` or clear the pages with `/browser disconnect`. |
| [`/plugins`](PluginInventory.md) | Read local user manifests. In a shell, use `hermes-dotnet plugins --source-home PATH` to inspect another home. |
| [`/platforms`](Platforms.md) | Check the local messaging host for this profile. Review a pause or resume decision for one retrying adapter. |
| [`/billing`](Billing.md) | Check your signed-in Nous balance. Use `/billing plan` to check your subscription. |

Type these commands at the idle private prompt. The terminal palette is also available in connected and managed GGUF chats.

## Named projects

A [project](Projects.md) groups existing folders in one profile. A conversation uses one folder at a time. Add the folders you want to work in and choose a primary folder for new conversations.

```sh
hermes-dotnet project create "Release work" ./app ./docs --slug release --primary ./app
hermes-dotnet project add-folder release ./service --label api
hermes-dotnet project label release ./docs --label manual
hermes-dotnet project list --json
hermes-dotnet project show release
hermes-dotnet project rename release "Fall release"
hermes-dotnet project edit release --description "Coordinate code and documentation"
hermes-dotnet project set-primary release ./service
```

Use the ID or slug returned by `project list`. `projects` is an alias for `project`. Renaming keeps the slug. Without `--primary`, the first folder becomes primary. You can also create a project with no folders and add them later. To clear a label, run `project label ID PATH` without `--label`.

```sh
hermes-dotnet project chat release
hermes-dotnet chat --project release --folder ./app
hermes-dotnet --project release --label manual -z "Summarize the README" --read-only --json
hermes-dotnet sessions new "Release notes" --project release --folder ./docs
hermes-dotnet project sessions release
hermes-dotnet project sessions release "release notes" --archived --json
```

`--project` uses the primary folder unless you specify a registered path with `--folder` or a unique member label with `--label`. You can use the same options with `tools`. A resumed conversation must match that folder. For a directory chosen directly, use `--workspace DIR` on its own. Named project selection applies to ordinary `chat` sessions on this device. The profile's workspace stays unchanged.

Use `project use` to change the default workspace for the profile. `project create ... --use` also saves the new project's primary folder. A star in the project list marks a project containing the current default folder.

```sh
hermes-dotnet project use release --label api
hermes-dotnet project use
hermes-dotnet project remove-folder release ./docs
hermes-dotnet project archive release
hermes-dotnet project list --all
hermes-dotnet project restore release
```

`project use` with no ID clears the saved workspace. Changing the primary folder, removing a member or archiving a project leaves the saved workspace and files intact. Existing conversations keep their original folders. Project history includes conversations in member folders and their subdirectories. `project sessions ID --archived` shows archived conversations. `project list --archived` lists archived projects.

## Settings and profiles

Use `--home ROOT` and `-p NAME` or `--profile NAME` to select an agent. The default root is the platform's local application data directory under `HermesDotNet`. The selected agent stores its state under `ROOT/profiles/NAME`. Ordinary commands default to the `default` profile. The API server defaults to `api`. Migration takes a new name via `--name`.

```sh
hermes-dotnet profiles list
hermes-dotnet profiles create research
hermes-dotnet -p research setup --provider lm-studio --model MODEL_ID
hermes-dotnet -p research config show
hermes-dotnet -p research config get model
hermes-dotnet -p research config set context-window 32000
hermes-dotnet -p research config set output-tokens 4096
hermes-dotnet -p research config set subagent-limit 2
hermes-dotnet -p research config set subagent-iterations 8
hermes-dotnet -p research config set access read-only
hermes-dotnet -p research config unset workspace
hermes-dotnet -p research model MODEL_ID
```

Provider presets include Ollama, LM Studio, OpenRouter, Anthropic, OpenAI, DeepSeek, Groq, Mistral and Gemini. `setup` displays the credential environment variable for the selected preset. Configure that variable in the environment of the process that runs the client. The profile stores its name. For a compatible endpoint, choose one of `chat-completions`, `responses` or `anthropic`. The [provider guide](../src/Hermes.Runtime/README.md) lists wire formats, retries and limits.

```sh
hermes-dotnet setup --provider custom --protocol chat-completions \
  --base-url http://127.0.0.1:8080/v1 --model MODEL_ID
hermes-dotnet setup --provider custom --protocol responses \
  --base-url https://example.org/v1 --key-env MY_PROVIDER_TOKEN --model MODEL_ID
```

Changing the endpoint clears the previously selected key variable. Specify `--key-env` explicitly when the new server needs a credential. Use HTTPS for remote providers. Loopback HTTP is supported. `doctor` checks whether a model and required credential are configured locally. `models` asks the provider for available models.

Chat flags such as `--provider`, `--model`, `--base-url`, `--reasoning`, `--context-window`, `--output-tokens`, `--vision` and `--max-turns` override settings for the current invocation. New sessions record their chosen model. On resume, `-m` temporarily overrides a saved model. `--run-budget SECONDS` sets a time limit per turn. The tool round limit is 1–500. When it is reached the host requests a final answer with tools disabled.

The runtime combines duplicate calls within a round, detects repeated calls with unchanged results and warns the model about short repeating cycles. After five failed attempts or five unchanged reads it can decline an identical request while allowing other work to continue. A successful edit resets the read checks. A read may run again if compaction removed its result. Web searches and delegation each have a separate limit of 50 calls per turn.

Use [`/btw QUESTION`](TerminalSideQuestions.md) to ask about recent conversation text without adding a turn. In the interactive terminal, `/btw --cancel` stops waiting for that separate answer.

Use `/agents` or `/tasks` to review [parallel workers](TerminalWorkers.md). Ctrl+T toggles the live monitor during an interactive turn. The [subagent guide](Subagents.md) describes the approval, cost and storage boundaries.

Interactive `chat` sessions can offer up to three [fallback models](Fallbacks.md) when a request fails before generation begins. This setting starts off. Each switch requires permission to send the active conversation to the next provider.

### Choose a model interactively

In a terminal, run `hermes-dotnet setup` to choose a provider by name or number. Choose `custom` to enter a Chat Completions base URL. To select a model for the current route or discover models from a specific endpoint, use one of these commands.

```sh
hermes-dotnet model pick
hermes-dotnet setup --provider ollama --interactive
hermes-dotnet setup --provider custom --base-url https://example.org/v1 --key-env MY_PROVIDER_TOKEN --interactive
```

The picker reads the selected provider's model catalog. Use `n` and `p` to page, `/term` to filter and `/` to clear the filter. Enter a listed number or an exact model ID. Prefix a literal ID with `=` when it could be read as a command or number. If discovery is unavailable, you can still enter an ID manually. Enter keeps the displayed model and `q` cancels without saving.

`model pick` saves the route and model for this profile. In a conversation, `/model pick` changes the model for that conversation only. For automation, use `models --json` and `setup --provider NAME --model ID` or `model ID`. The picker requires an interactive terminal.

### Nous Portal

Use an interactive terminal with `hermes-dotnet models --portal`, then `hermes-dotnet chat --portal --model MODEL_ID`. Each invocation starts a separate [device sign-in](Portal.md). Approve only your own code. The credential remains in memory for the active profile and process. For unattended commands use an explicitly configured provider key.

### Toolsets and Docker

```sh
hermes-dotnet config set disabled-toolsets Web,Mcp,Delegation
hermes-dotnet config unset disabled-toolsets
hermes-dotnet config set docker-image example/tools:dev
hermes-dotnet config set docker-executable /usr/bin/docker
hermes-dotnet config set docker-network false
hermes-dotnet config set docker-writable false
hermes-dotnet config get docker-image
hermes-dotnet config unset docker-image
```

Use `disabled-toolsets` to narrow the tools available in the selected profile. Names are `Files`, `Terminal`, `Skills`, `Memory`, `History`, `Planning`, `Routines`, `Board`, `Delegation`, `Web`, `Mcp`, `Clarify`, `Images`, `A2A` and `Desktop`. Use `All` to disable every group. Other access and approval settings still apply.

Use `hermes-dotnet config set tool-search true` to let the model [find tools on demand](../src/Hermes.Tools/README.md#find-tools-on-demand) in interactive Ask mode. Search covers enabled Kanban and MCP tools and keeps their normal approval requirements.

For Docker terminals, replace the example image with a trusted image already present in your local Docker Engine. Set the image first. Selecting an image resets the optional executable path, disables networking and mounts the workspace read-only. `docker-executable` accepts an absolute path to the Docker CLI. Enabling `docker-network` or `docker-writable` expands what an approved terminal command can access. Unsetting `docker-image` restores host terminal execution. These settings apply to the terminal tool only.

### SSH terminal

Configure the host and user explicitly. These examples use shell quoting for Bash.

```sh
hermes-dotnet config unset docker-image
hermes-dotnet config set ssh '{"host":"example.test","user":"dev","remoteDirectory":"~/project","port":22}'
hermes-dotnet config get ssh
hermes-dotnet config unset ssh
```

Choose a trusted host already present in `known_hosts`. The client accepts optional absolute local paths named `identityFile`, `knownHostsFile` and `executable`. It never requests a password. Commands require individual approval. The remote directory is separate from the local workspace. Stopping the local SSH client can leave a command running remotely. See [SSH setup](../src/Hermes.Tools/README.md#run-over-ssh).

### Optional Python execution

The [local Python execution](Code.md) tool, `execute_code`, is off by default. Choose a trusted Python 3 executable installed outside the workspace and profile tree. Use an absolute path for this computer. The example uses a Linux system interpreter.

```sh
hermes-dotnet config set code '{"interpreter":"/usr/bin/python3","timeoutSeconds":60,"maxToolCalls":10}'
hermes-dotnet tools --workspace ./project
hermes-dotnet chat --workspace ./project --access ask
hermes-dotnet config unset code
```

The agent can request execution in an interactive local workspace with Ask mode and the Terminal toolset enabled. Each run requires approval of the source. Python runs under your operating-system account and can access local files and the network. Review every line before approving. Each run starts a new process in a private temporary directory. Docker, SSH, chat-only, read-only and unattended turns do not offer this tool.

The allowed timeout is 1–600 seconds. The callback limit is 0–50. Set `maxToolCalls` to zero to disable tool callbacks. Normal tool approvals still apply to callbacks. The defaults are 300 seconds and 50 calls.

## Sessions and migration

Close older native clients before upgrading a profile. If an earlier installation stopped during a worker, background job or library edit, check the held records with `hermes-dotnet sessions recover-legacy --json`. After every older instance using this profile has exited, run `hermes-dotnet sessions recover-legacy interrupt` in a local terminal and review the counts. The command always asks for approval when there is work to release, even with `--yes`. It marks work interrupted without retrying it. Inspect the affected files before repeating an edit. See [operation recovery](OperationRecovery.md).

Inspect private work from another terminal using the same profile.

```sh
hermes-dotnet sessions plan ID
hermes-dotnet sessions goal ID
hermes-dotnet sessions goal ID pause
hermes-dotnet sessions loop ID
hermes-dotnet sessions loop ID pause
```

Use the chat ID in place of `ID`. Open the chat interactively to review a [goal or loop](Goals.md) before resuming.

Use a full ID, unique ID prefix, exact title or `latest` for a native session. `-c` continues the latest active chat. `-r ID` resumes a specific chat. Session history and search operate within the selected profile.

```sh
hermes-dotnet sessions list --limit 20 --json
hermes-dotnet sessions new "Release notes" --workspace .
hermes-dotnet sessions show SESSION_ID
hermes-dotnet sessions search "release"
hermes-dotnet sessions rename SESSION_ID "Release 2"
hermes-dotnet sessions pin SESSION_ID
hermes-dotnet sessions branch SESSION_ID --through 5
hermes-dotnet sessions model SESSION_ID --json
hermes-dotnet sessions model SESSION_ID --model MODEL_ID
hermes-dotnet sessions compress SESSION_ID "Retain the decisions"
hermes-dotnet sessions archive SESSION_ID
hermes-dotnet sessions list --archived
hermes-dotnet sessions restore SESSION_ID
hermes-dotnet sessions export SESSION_ID --output ./conversation.md
hermes-dotnet sessions export SESSION_ID --format json --output ./backup.json
hermes-dotnet sessions import ./backup.json
hermes-dotnet sessions import-hermes ./state.db
hermes-dotnet usage
hermes-dotnet usage --from 2026-01-01 --through 2026-01-31 --json
```

The `[API]` marker identifies conversations shared with API clients. Run `hermes-dotnet sessions branch SESSION_ID` and use the returned ID to continue privately. The original conversation remains shared.

`sessions model SESSION_ID` reports the proposed destination and whether a provider change requires confirmation. Select a model with `--model MODEL_ID` and review the prompt. Noninteractive use of this command requires `--yes` when changing providers. In a chat, use `/model MODEL_ID`. An imported history, restored history or private branch without a known provider also needs a first review. The choice sends no messages. An ordinary prompt’s `--model` or `--yes` cannot bypass this check.

The [usage report](Usage.md) groups reported tokens by UTC date, model and session. Range boundaries are inclusive. All-time totals include older usage with no date. A date-filtered report excludes those tokens from totals and shows them separately. `--limit N` limits the text rows per section. The JSON report includes all rows.

Markdown omits system and private reasoning rows. **Full JSON backups can contain private instructions, reasoning, attachments, tool arguments and results.** Protect the export like the profile database. JSON or JSONL imports create new sessions. Use `--restore-workspace` only with trusted imports. `sessions import-hermes STATE.DB [ID]` reads a Python Hermes database.

### Context and insights

```sh
hermes-dotnet context SESSION_ID
hermes-dotnet context latest --all
hermes-dotnet sessions context SESSION_ID --json
hermes-dotnet insights
hermes-dotnet insights --days 14 --source native --json
```

`context` estimates the active [context window](Context.md). The five rows of the grid contain 100 cells. Each cell represents approximately one percent of the window. Small categories get a visible cell. Use the token table for more precise estimates. The output reserve is part of the unoccupied space. Input headroom accounts for that reserve.

Use `--all` or `/context all` for message, toolset and skill index estimates. The text view shows up to 15 rows per detail section. JSON includes every detail row, with anonymous labels for skills. It omits transcript text, prompts, filenames and attachment contents. In a new chat, `/context` estimates the starting prompt without creating a conversation or loading project instructions. Dynamic tool schemas can be absent. These estimates are local. Use `/usage` for recorded session totals.

`insights` defaults to 30 days through today in UTC. Choose 1–3650 days with `--days N` or a bare number. The weekday series runs Monday through Sunday. Activity, streaks and peak hours count saved messages, including archived conversations and copied branch history. Tool counts record requests and skill counts record `skill_view` calls. Model totals use dated provider reports, so their coverage can differ. `--limit N` limits the text display to 1–200 rows per ranked list, with 10 by default. JSON keeps all rows.

The desktop and CLI share one native profile history. `--source native` and `--source all` both stay in the selected profile. Separate messaging routes stay isolated. The report can show model, tool and skill names. It includes no session titles, message bodies, tool arguments or file contents.

### Preview or compact a conversation

```sh
hermes-dotnet sessions compress SESSION_ID --preview --json
hermes-dotnet sessions compress SESSION_ID here 3 --preview
hermes-dotnet sessions compress SESSION_ID --keep 3
```

`--preview` and `--dry-run` estimate the change locally, without calling a model or saving a summary. In the JSON response, `preview` identifies this mode and `changed` indicates whether the estimate found a shorter version. A saved summary can differ from the estimate. **Omitting the preview flag can send older exchanges to the selected provider and incur charges.**

Use `/compact` or `/compress` in a chat. Add a focus such as `/compact Keep the schema decisions`, or specify a boundary such as `/compress here 3 --preview`. Both `here N` and `--keep N` protect complete exchanges from the Nth most recent user message onward. Choose 1–100 exchanges. Bare `here` keeps two. A short chat may stay unchanged. Saved summaries affect future model context while the original transcript remains available in history.

### Local history recall

Use `sessions search WORDS` for a simple text search. `sessions recall` adds filters, session links and message windows. It reads the selected profile locally without sending excerpts to a model.

```sh
hermes-dotnet sessions recall
hermes-dotnet sessions recall '"release notes" AND sign*' --after 7d --sort newest --limit 5
hermes-dotnet sessions recall --session-id SESSION_ID --role-filter user,assistant --json
hermes-dotnet sessions recall --session-id SESSION_ID --around-message-id 125 --window 4
hermes-dotnet sessions recall --session-id CHILD_ID signing --include-lineage
hermes-dotnet sessions recall installer --exclude-session-id SESSION_ID --detail full
```

Replace `SESSION_ID` with the full ID or session link returned by recall and `125` with its `match_message_id`. Keep the same role filter when reading a window. `--role-filter` accepts `user,assistant,tool` and defaults to `user,assistant`. `--after` includes the start time and `--before` excludes the end time. Repeat `--exclude-session-id` to skip additional families. See [history search](History.md) for query syntax and limits.

In an interactive chat, use `/recall` for recent conversations, `/recall "release notes"` for matches and `/recall @session:default/SESSION_ID #125` to inspect a match. Active rows from the current chat stay out of interactive recall. Use `/history` to see them. These commands print excerpts in the terminal and leave the conversation unchanged.

The agent's separate `session_search` tool can also request summaries when you set `config set recall-summaries true`. This is off by default. Approved summaries send selected history to the current provider and may incur charges. The terminal's `sessions recall` and `/recall` commands remain local. See [history recall](History.md).

### Native profile backups

**Keep the ZIP private.** It is unencrypted. Conversations, attachments, notes, drafts, held inputs and local paths may contain secrets even though the archive excludes dedicated credential files.

```sh
hermes-dotnet -p research backup ./research.zip
hermes-dotnet -p research backup ./research.zip --apply
hermes-dotnet restore ./research.zip --name recovered
hermes-dotnet restore ./research.zip --name recovered --apply
```

Preview first and pause changes to the profile or archive before approving. Each `--apply` invocation takes a fresh preview and checks it again before writing. Without `--apply`, the commands only report the file list, counts, paths and warnings. Add `--json` for structured output. A general `--yes` cannot approve either operation.

Choose a new ZIP path outside the profiles directory. `backup export FILE` and `backup -o FILE` are equivalent to `backup FILE`. `backup preview FILE` always previews. Restore a native archive with `restore FILE --name NAME` or `backup restore FILE --name NAME`. Use `--home ROOT` to choose a different data root. The destination profile must be new.

The draft file count (`localAttachments` in JSON) covers unsent local attachments saved on disk. Save and close other desktop windows before previewing to include their pending changes. Gateway drafts, group room drafts and draft workspace bindings are excluded.

The archive includes selected settings, identity, sessions, project metadata, board tasks, routine history, memories and skill guides. Workspace files, skill resources, messaging routes, execution settings, service credentials and custom endpoints stay behind. The restored profile starts in chat-only mode with queued inputs held, routines paused and their workspace and delivery settings cleared. Review the imported instructions and conversations before enabling tools. See [Profile backups](Backup.md) for the full list and limits.

### Migration

For a [profile migration](Migration.md), preview the selected files before importing into a new profile.

```sh
hermes-dotnet migrate /path/to/legacy-home --name recovered
hermes-dotnet migrate /path/to/legacy-home --name recovered --apply
hermes-dotnet migrate openclaw /path/to/.openclaw --name imported
hermes-dotnet migrate openclaw --source /path/to/.openclaw --name imported --apply
hermes-dotnet migrate claude-code /path/to/.claude --name writing
hermes-dotnet migrate codex --source /path/to/.codex --name coding
hermes-dotnet migrate cursor /path/to/.cursor --name editor
```

Named agents support both a positional source and `--source`. Choose one. OpenClaw sessions are excluded. For a Python Hermes home named after a supported agent in the current folder, pass its relative path, such as `./openclaw`.

Claude Code, Codex and Cursor import text guides from `skills` and global instructions from `CLAUDE.md` or `AGENTS.md`. These instructions become entries in the new profile's long-term memory. Use `--no-identity` to skip them. Codex also imports Markdown notes from `memories`, and Cursor can import Markdown and MDC files from `rules`. Use `--no-memory` to skip these additional entries. Cursor file filters are discarded, so review rules before applying them profile-wide. All three sources exclude provider settings, credentials and sessions.

Exclude sections with `--no-provider`, `--no-identity`, `--no-memory`, `--no-skills` or `--no-sessions`. Use the same options on preview and import. Migration refuses an existing destination. Review imported text and configure the provider credential before use.

## Skills, memory and automation

```sh
hermes-dotnet skills list
hermes-dotnet skills create check-build --description "Check a build" "Run the project's build and report failures."
hermes-dotnet skills show check-build
hermes-dotnet skills import check-build ./SKILL.md
hermes-dotnet memory add "Use metric units" --target user
hermes-dotnet memory patch "metric" "SI" --target user
hermes-dotnet memory replace "SI" "Use SI units for temperatures" --target user
hermes-dotnet memory remove "temperatures" --target user
hermes-dotnet tools --workspace .
hermes-dotnet mcp list
```

The default note target is `memory`. Patches, replacements and removals require an unambiguous match. Local guides can override bundled guides. Deleting a local guide archives it. The `tools` command lists workspace and library tools for the chosen mode. Interactive host tools can also be available during a turn. See [MCP configuration](MCP.md) for provider-independent tool servers.

Use the following commands to preview and transfer a local skill package. Inspect the source and listed files before applying. Exports require a new `.skill` or `.zip` file outside the active profile and bundled guides. Import accepts a package, local guide directory or `SKILL.md`. Only the single-source form previews by default. The older `skills import NAME SKILL.md` command above directly saves a named guide.

```sh
hermes-dotnet skills export check-build ./check-build.skill
hermes-dotnet skills export check-build ./check-build.skill --apply
hermes-dotnet -p research skills import ./check-build.skill --category build
hermes-dotnet -p research skills import ./check-build.skill --category build --apply
```

To archive the original guide after checking the transferred copy, use `hermes-dotnet skills delete check-build`.

### Learning journey

The [Star Map](Starmap.md) and terminal timeline use the same local activity records. Viewing either makes no model requests. Activating a guide via `--skills`, `/skill NAME` or its shortcut records a use. Previewing it with `skills show` leaves the count unchanged.

```sh
hermes-dotnet journey
hermes-dotnet journey list
hermes-dotnet learning --reveal 0.5 --width 88 --height 22 --no-color
hermes-dotnet journey --play --fps 12
hermes-dotnet memory-graph --include-memory --json
```

`learning` and `memory-graph` are aliases for `journey`. Use `--reveal` from 0 to 1 to move from the oldest entries to the present. In an interactive terminal, `--play` animates the timeline at 1–60 frames per second. Ctrl+C cancels playback and restores the terminal. Width accepts 32–300 columns and height accepts 8–120 rows. Redirected output defaults to plain text. Use `--no-color`, `NO_COLOR` or `--force-color` to control color.

`journey --json` returns the graph with nodes, edges, clusters and statistics. `journey list --json` returns entry metadata in timeline order. **The final example includes private memory text.** Omit `--include-memory` to leave notes out. Edit the underlying entries with `skills` and `memory`.

### Official Skills Hub

Browse and search the [Skills Hub](SkillHub.md) catalog without network access. The first catalog comes with the application. `skills refresh` explicitly downloads updated catalog metadata for the selected profile.

```sh
hermes-dotnet skills browse --page 1 --size 20
hermes-dotnet skills search communication --category communication --limit 10 --json
hermes-dotnet skills refresh
hermes-dotnet skills inspect official/communication/one-three-one-rule
hermes-dotnet skills install official/communication/one-three-one-rule
```

Use the full identifier returned by search. `skills inspect` and its alias `skills preview` download the selected official package and show the source revision, destination and file contents. An index-only entry cannot be installed. Review each file, since installed instructions can influence future agent actions. The installer does not execute scripts.

Interactive `skills install` displays the downloaded files and asks for confirmation before writing the reviewed package. In a script or with `--json`, the default is a preview. To apply a reviewed version, use the full 40-character `revision` from the inspection in place of `REVIEWED_SHA`.

```sh
hermes-dotnet skills inspect official/communication/one-three-one-rule --json
hermes-dotnet skills install official/communication/one-three-one-rule --apply --revision REVIEWED_SHA --json
```

If the source revision has changed, installation stops. Review the current files before trying again. The generic `--yes` flag cannot approve a remote installation. The terminal masks credential-like text, including some synthetic examples in pre-reviewed public guides.

### Scheduled routines

Use `routines destinations` to inspect configured report recipients. To authorize delivery on each run, review the target with `routines update ID --deliver ALIAS`. Use `routines update ID --local-only` to remove it. See [scheduled reports](Messaging.md#scheduled-reports) for credentials, allowlists and delivery rules.

```sh
hermes-dotnet cron add --name "Weekly summary" --schedule "0 9 * * 1" \
  --zone UTC --prompt "Summarize open items" --workspace .
hermes-dotnet cron list
hermes-dotnet cron update ROUTINE_ID --schedule "every 2h"
hermes-dotnet cron pause ROUTINE_ID
hermes-dotnet cron resume ROUTINE_ID
hermes-dotnet cron run ROUTINE_ID
hermes-dotnet cron history ROUTINE_ID
hermes-dotnet cron tick
hermes-dotnet cron watch
```

`cron` and `routines` are aliases. Schedules include durations, ISO timestamps, common aliases and cron expressions. `tick` checks for due jobs once. `watch` runs the scheduler until stopped. Scheduled model calls can incur provider charges. See the [Kanban guide](Board.md) for persistent tasks, assignments, dependencies and reviews.

Use `--repeat once`, a count or `--repeat forever`. Select `--skip-missed` or `--catch-up` when creating or updating a routine. Cron schedules also support `--jitter-seconds N` from 0 to 3600 and `--grace MINUTES`. `cron resume ID --schedule "in 15m"` rearms a one-shot. `cron resume ID --run-now` marks it due for the scheduler or the next `tick`. For direct execution, `cron run ID --prompt "Extra context"` adds instructions for that run only. See [Routines](Routines.md).

### Routine inbox

```sh
hermes-dotnet routines inbox
hermes-dotnet routines inbox --unread --routine ROUTINE_ID --status succeeded --query weekly --limit 20 --offset 0 --json
hermes-dotnet routines inbox RUN_ID
hermes-dotnet routines read RUN_ID
hermes-dotnet routines unread RUN_ID
hermes-dotnet routines read --all --routine ROUTINE_ID
```

`inbox` is shorthand for `routines inbox`. The terminal leaves read flags unchanged when displaying results. Use the run ID for a full result and the routine ID to filter a schedule. Omit `--routine ROUTINE_ID` from `read --all` to mark the whole profile read.

The JSON list includes the profile-wide `unreadCount` and a page of `items` with previews up to 640 characters. `--query` matches literal text in names and full results, ignores case and accepts up to 256 characters. `--limit` accepts 1–200 and defaults to 100. `--offset` starts at zero. When an available conversation matches the result, use its `sessionId` with `-r SESSION_ID` and keep the original `--home` and `-p` options.

Completed answers, failures, cancellations and interruptions arrive unread. See `routines history ROUTINE_ID` for running, missed, empty and silent attempts. The [routine guide](Routines.md) explains how desktop and terminal share read flags.

## Generated images

Image generation is disabled by default. To enable the approval-based image tool, configure a separate image provider with its own API root, model ID and optional credential variable name. See [image settings](Images.md) for accepted options and provider requirements. Generation can incur charges.

```sh
hermes-dotnet config set images '{"baseUrl":"https://images.example.invalid/v1","model":"example-image-model","keyVariable":"MY_IMAGE_KEY"}'
hermes-dotnet images list --json
hermes-dotnet images export IMAGE_ID ./saved.png
hermes-dotnet images delete IMAGE_ID
hermes-dotnet config unset images
```

Use the full identifier returned by `images list`. These management commands read the selected profile's local cache. Export writes a new PNG and refuses to replace an existing file. Deletion requires confirmation or an explicit `--yes`.

## Speech files

Configure [transcription and speech](Speech.md) separately in desktop Settings, or choose an endpoint and model for a single command. A new endpoint starts without the old credential variable. Use `--key-env NAME` to select the environment variable for an authenticated route. Supported provider identifiers are `openai`, `elevenlabs` and `xai`. Each command sends the selected recording or text to that route and can incur a provider charge.

```sh
hermes-dotnet transcribe ./note.wav --language en
hermes-dotnet transcribe ./note.wav --output ./transcript.md
hermes-dotnet speak "Meeting at two" --output ./notice.mp3
hermes-dotnet speak --input ./notes.md --output ./notice.wav --speed 1.1
hermes-dotnet transcribe ./note.wav --base-url http://127.0.0.1:8080/v1 --model MODEL_ID
```

Use `--prompt` for compatible transcription vocabulary hints. Choose synthesis options with `--voice`, `--audio-format`, `--language`, `--speed` or `--instructions` when the selected provider supports them. `speak` requires a destination and never auto-plays the audio. The saved extension follows the actual audio container. A fallback format cannot overwrite an unrelated file. Existing requested files require confirmation or `--yes`. Speech commands leave the saved profile and chat history unchanged.

## Scripts and batch jobs

`-Q` prints only the final answer. `--no-stream` waits for a complete answer before printing. `--json` returns one result object per submitted turn. `--format stream-json` emits JSON lines with an initial `system` event, visible `text` deltas, native `tool_use` and `tool_result` events and a terminal `result`. The result includes `session_id`, `exit_code`, `text`, `tokens`, `duration_ms` and an optional `error`. Treat event logs as private. Even a redacted tool preview can contain project data.

```sh
hermes-dotnet -z "Summarize" --format stream-json
printf '%s\n' 'First question' '{"id":"two","prompt":"Second question"}' | hermes-dotnet batch
hermes-dotnet batch --input ./prompts.jsonl --output ./results.jsonl
```

Batch mode processes nonblank lines in order. Supply plain text or JSON objects with a string `prompt`, `query` or `input` and optional string `id`. Each prompt starts its own chat. Batch mode uses chat-only access by default. To allow scoped file reads, specify `--read-only --workspace DIR`. Batch outputs one JSON object per line, continues after individual failures and refuses to overwrite an existing output file.

For ShareGPT research data, use `trajectory export SESSION_ID --output FILE`, `trajectory generate --input FILE --output DIR` or `trajectory compress --input FILE --output FILE`. Ordinary chats never write training records automatically. See [Research trajectories](Trajectories.md) for privacy, filtering, resume, token estimates and dry runs.

Successful commands return 0. Operational failures and unsuccessful batch items return 1, argument problems return 2 and interrupted turns return 130. Errors before submission can appear on stderr without a result event.

## API, gateway, messaging and editors

Configure `API_SERVER_KEY` in the server and native client environments before launching either. Keep it out of command arguments and shell history.

For signed incoming webhooks, add `--webhooks FILE` to `serve` or `gateway run`. Keep the route file outside the model's workspace and follow the [webhook setup guide](Webhooks.md). Incoming events can start billable requests.

```sh
hermes-dotnet --profile api setup --provider ollama --model MODEL_ID
hermes-dotnet serve --port 8642
hermes-dotnet gateway status --origin http://127.0.0.1:8642
hermes-dotnet gateway list
hermes-dotnet gateway inbox --limit 20 --json
hermes-dotnet gateway read SESSION_ID
hermes-dotnet gateway unread SESSION_ID
hermes-dotnet gateway todos SESSION_ID --json
hermes-dotnet gateway chat -z "Hello" --json
hermes-dotnet gateway context SESSION_ID --json
hermes-dotnet gateway chat --resume SESSION_ID
hermes-dotnet gateway chat --executable hermes --gateway-profile default --start
```

Run the client commands in a second terminal. `gateway run` aliases `serve`. Native gateway connections default to the local API unless a gateway executable is configured. An explicit `--origin` selects the native API. `gateway attach --json` is a private bootstrap command. It emits a single-use ticket for an already running native server. When given an explicit `--profile`, it requires the server to confirm the same profile name before printing a ticket. It accepts `--start` and `--recover` for client compatibility. It does not daemonize a native server. The executable route uses the selected upstream CLI's own bootstrap behavior.

Use `gateway context SESSION_ID` or type `/context` in an interactive gateway conversation to request the session owner's report. Some servers have no breakdown before the first turn. In that case the JSON response has `available` set to `false`. When `hasBudgetDetails` is false, only the category and window estimates are available. The measured provider count may differ from the estimated category sum. Local toolset and skill details stay on the host.

The API defaults to a dedicated profile with no workspace. Explicit `serve --workspace DIR` enables scoped WebSocket file tools with approvals for edits. `serve --group-profiles alpha,beta` enables group rooms for two to six pre-existing profiles. **Shared room text goes to each selected member’s configured provider and can incur charges.** No memory, tools or profile history is shared. See [local server](Server.md) for endpoint details.

To receive authenticated agent-to-agent requests, add `--a2a FILE` to `serve` or `gateway run`. Keep that file outside the approved workspace. Use a separate credential for each caller and follow the [agent-to-agent guide](A2A.md). The endpoint is disabled by default.

`gateway inbox` accepts 1–200 results, default 50. Read status belongs to the gateway and is shared with its other clients. `gateway todos` and its `gateway plan` alias retrieve the task list without downloading the transcript or running the model. During a gateway chat, `/activity` shows the current task list. The original `/todos` command is forwarded.

If the connected owner restarts and lists a lost turn, use `/q` and [review the affected execution](TerminalDiscard.md) with `/discard ADMISSION_ID`. The attended shell also supports `sessions discard SESSION_ID --gateway --admission ADMISSION_ID`. Check external effects first. Confirmation can settle several inputs and the original gateway may start waiting work immediately.

### Remote gateways

Use `gateway controls ID` with the same connection options as `gateway todos ID`. In a connected terminal, `/controls` reads the owner’s saved goal, recurring checks and heartbeat. The desktop can also [review changes on a compatible owner](Goals.md#connected-conversations).

Use an HTTPS gateway URL including any deployment prefix. Loopback HTTP is supported for local testing. The server must issue one-use WebSocket tickets.

```sh
hermes-dotnet gateway discover --remote https://gateway.example.org/hermes --json
hermes-dotnet gateway list --remote https://gateway.example.org/hermes
hermes-dotnet gateway context SESSION_ID --remote https://gateway.example.org/hermes --json
hermes-dotnet gateway chat --remote https://gateway.example.org/hermes --resume SESSION_ID
```

`discover` and `status` inspect the remote server without sending a gateway login token. To connect, supply exactly one of `HERMES_REMOTE_SESSION_TOKEN` and `HERMES_REMOTE_BEARER_TOKEN` through your environment. The remote connection never uses `API_SERVER_KEY` or starts a configured local gateway executable.

For an access proxy, set both `HERMES_REMOTE_CF_ACCESS_CLIENT_ID` and `HERMES_REMOTE_CF_ACCESS_CLIENT_SECRET`, or supply `HERMES_REMOTE_X_API_KEY` as required. Proxy headers are sent during discovery too. **These credentials apply to whichever host you specify with `--remote`.** Check that URL before connecting and clear all remote variables before switching hosts. Keep secret values out of command arguments and shell history.

### Gateways over SSH

Use an OpenSSH alias, hostname or IP address, optionally prefixed by `user@`. Check the host key independently and configure noninteractive authentication first. The client uses strict host-key checking and requires the SSH server to permit forwarding to its loopback gateway. The remote account must have a compatible Hermes installation and access to the chosen profile.

```sh
hermes-dotnet gateway status --ssh lab
hermes-dotnet -p local gateway list --ssh user@lab --gateway-profile research
hermes-dotnet gateway context SESSION_ID --ssh lab --gateway-profile research --json
hermes-dotnet gateway chat --ssh lab --gateway-profile research --resume SESSION_ID
hermes-dotnet ask --gateway --ssh lab --port 2222 -z "What changed?" --json
```

`-p` selects local preferences. `--gateway-profile` selects the remote profile and defaults to `default`, independent of the saved local gateway settings. `--port` overrides the SSH port. Omitting it honors OpenSSH configuration. `--remote-hermes` accepts `hermes` or an absolute or quoted `~/` executable path without spaces or arguments. An explicit `--workspace` refers to a folder on the remote host for a new conversation.

By default the client attaches to an existing gateway. Add `--start` only when you want a compatible upstream CLI to start a gateway after a successful capability check. For a native .NET host, start `hermes-dotnet serve` on the host first. Its default profile is `api`. Configure `API_SERVER_KEY` for the remote command in that account's environment, then connect with `--gateway-profile api --remote-hermes /opt/hermes/cli/hermes-dotnet`. Keep the key out of command arguments.

The client uses a one-use ticket over SSH. It does not pass local API or remote HTTP login credentials to the SSH process. Choose one connection method per command. `--ssh` cannot be combined with `--origin`, `--remote`, `--executable` or `--recover`.

### Messaging and editors

Use `messaging status` to list configured adapters and `messaging run` to start them. Adapters include email, Telegram, Discord, Slack, Matrix and Mattermost. Each sender, chat and thread has an isolated chat-only profile. Configure allowlists and adapter credentials as described in [messaging](Messaging.md).

In an authorized messaging conversation, use `!personality [name|none]` to inspect, set or clear its reply style. `!context` shows an estimated token budget and `!context all` expands it. `!undo [N]` returns to the point before the last N turns. `!retry` repeats the last text prompt and may incur a provider charge. Undo and retry keep the original conversation as a separate branch.

Use `!insights 7` for one route's recent counts. To offer model choices, set `HERMES_MESSAGING_MODELS` to an array of per-profile aliases such as `[{"profile":"bridge","alias":"fast","model":"vendor/Small:v1"}]`. Use `messaging status` to validate the configuration. See [model choices](Messaging.md#model-choices) for limits and privacy.

Telegram voice notes require both `TELEGRAM_TRANSCRIBE_VOICE=true` and a valid transcription route in the selected profile. Enabling this sends authorized voice notes to that speech provider and can incur charges. Use `messaging status` to validate the configuration before running the adapters.

For an editor using Agent Client Protocol v1, launch `hermes-dotnet acp --workspace /absolute/project/path` over stdio. The optional workspace flag binds the connection to that directory. Otherwise the editor provides a working directory for each session. The adapter implements initialization, new/list/load/resume/fork/close, mode and model selection, streaming prompts, cancellation and one-time file-edit permission requests. It supports text, inline images when vision is enabled, text resources and resource links. A link contributes its URI only. Editor-provided MCP servers, arbitrary command execution, binary resource blocks and interactive credential setup are unavailable on this adapter. Configure credentials on the profile before launching it.

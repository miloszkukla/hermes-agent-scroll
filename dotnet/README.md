# Hermes Agent for .NET

A C# port of [Hermes Agent on `main`](https://github.com/miloszkukla/hermes-agent-scroll/tree/3adeaf6889d7de273a430f43b72c1df0ed474d2e) with an Avalonia desktop app, an interactive terminal client and a loopback API. The native applications share a streaming agent, tools and a profile format. They can run without Python, Electron or Node.js. Connecting to an existing Python Hermes installation is optional.

![Avalonia chat showing a response from the local test provider](docs/images/conversation.png)

## Start with a package

Extract the entire archive and keep `desktop` and `cli` together. Self-contained builds include the .NET 11 runtime. An inference service and its model weights are separate.

| Platform | Desktop | Terminal |
| --- | --- | --- |
| Linux x64 | `./desktop/Hermes.Desktop` | `./cli/hermes-dotnet` |
| Windows x64 | `desktop\Hermes.Desktop.exe` | `.\cli\hermes-dotnet.exe` |
| macOS on Apple Silicon | `desktop/Hermes.app` | `./cli/hermes-dotnet` |

Linux needs a graphical session for Avalonia, X11 or XWayland and the usual system libraries for fonts, graphics and .NET. The archives are unsigned. The macOS application has no notarization. For a trusted local build, use the source instructions below.

1. Choose **Set up a model**. For a running Ollama server select **Ollama → Load models**, choose an installed model and save. For a hosted model, select its provider and use an environment variable or an in-memory key. The [Nous sign-in guide](docs/Portal.md) covers device authorization.
2. Select **Chat only** for a conversation without agent tools, or select **Project** and a permission mode to work with files. Review each proposed operation. A local shell command can use your user account’s filesystem and network privileges.
3. Enter a message and press **Enter**. Try **Ctrl+K** for actions or type `/` to discover commands. For previous work, choose **Import a profile** or **Connect to Hermes**.

On Linux, use `/codex` for a [separate Codex text chat](docs/Codex.md) with a trusted installed executable and profile-specific device sign-in. The [terminal commands](docs/TerminalCodex.md) use the same account. You can [check local compatibility offline](docs/Codex.md#check-compatibility-offline).

To [find and save a public model](docs/ModelHub.md), open `/local` → **Model library… → Hugging Face…**. You can review file sizes, memory estimates and checksums before downloading.

Already have GGUF files? Type `/local` to [compare builds, keep a private copy](docs/ModelCatalog.md), [assemble a split set](docs/DesktopModelAssembly.md) or [inspect size and memory requirements](docs/Desktop.md#local-gguf-files). On Linux you can also review a trusted `llama-server` executable and launch a private text chat. The [terminal instructions](docs/LocalTerminal.md) cover the same workflow.

For terminal use, replace `MODEL_ID` with an installed model. The commands below assume a Linux package and an existing Ollama server.

```sh
./cli/hermes-dotnet models --provider ollama
./cli/hermes-dotnet setup --provider ollama --model MODEL_ID
./cli/hermes-dotnet chat --workspace .
./cli/hermes-dotnet -z "Explain how to build this project." --read-only --workspace .
./cli/hermes-dotnet desktop
```

## Build and test

Install a stable **.NET 11 SDK**. The project targets `net11.0` with Avalonia 12.1.6. Run from the source directory containing `Hermes.slnx`.

```sh
dotnet restore Hermes.slnx -p:Configuration=Release
dotnet build Hermes.slnx -c Release --no-restore -m:1
dotnet test Hermes.slnx -c Release --no-build -m:1
dotnet run --project src/Hermes.Desktop -c Release --no-build
dotnet run --project src/Hermes.Cli -c Release --no-build -- --help
```

Tests use temporary profiles, fake providers, local transports and Avalonia headless windows. Optional upstream gateway checks require isolated fixtures. See [verification](docs/Verification.md) for details and the checks performed on this port.

Run an offline end-to-end check with the .NET 11 SDK and a built or extracted CLI. The script starts a loopback test provider, checks streaming and session recovery across processes, exports a conversation and locates the desktop executable. It removes its temporary profile when finished.

```sh
dotnet run --file scripts/Smoke.cs -- src/Hermes.Cli/bin/Release/net11.0/hermes-dotnet
```

On Windows, append `.exe` to the executable name.

For comparison with the original Python gateway on Linux, [run the optional gateway checks](docs/Verification.md#original-gateway-integration) against a clean checkout and its prepared virtual environment.

To produce a self-contained archive and SHA-256 digest, use the standalone `scripts/Publish.cs` in the source tree. Choose a fresh output directory or move an earlier archive first. It accepts `linux-x64`, `linux-arm64`, `win-x64`, `win-arm64`, `osx-arm64` and `osx-x64`. Cross-publishing does not test the target OS.

```sh
dotnet run --file scripts/Publish.cs -- linux-x64 artifacts
```

## Profiles and privacy

**Keeping archived chats** — [automatic deletion](docs/Retention.md) starts off. Only a fresh native database can enroll. Use `/autoprune` to inspect or change the choice for this profile.

**Upgrading an existing native profile** — close all older desktop, terminal and service instances first. The session database now tracks active operations across runtime directories. See [operation recovery](docs/OperationRecovery.md) for older jobs and edits that require a decision after an interrupted upgrade.

The default root is `HermesDotNet` inside the operating system’s local application data directory. Each agent has its own `profiles/<name>` directory. Pass `--home ROOT --profile NAME` to the CLI or desktop to use a chosen location. The native store is separate from the Python app’s home. Use [migration](docs/Migration.md) to copy supported data into a fresh profile.

Chat history, file attachments, memory, routines, cached images and saved drafts can contain sensitive content. The local profile is unencrypted. Keep it private and outside repositories. Model calls can transmit conversation context, selected project instructions, uploaded assets and tool results to the configured endpoint. Hosted calls can incur charges. The desktop runs enabled routines while open. Messaging, API serving and inbound webhooks require explicit setup.

To hold new work while inspecting the agent, use the [desktop pause control](docs/Desktop.md#pause-new-work) or [`hermes-dotnet pause`](docs/TerminalPause.md). Active turns can finish. A pause persists across restarts.

## Guides

| Goal | Read |
| --- | --- |
| Understand the scope and design | [Behavioral parity review](docs/Parity.md) · [Command comparison](docs/CommandParity.md) · [Port coverage and differences](docs/Port.md) · [Code map and development guide](docs/Development.md) · [Verification](docs/Verification.md) |
| Use the application | [Desktop](docs/Desktop.md) · [Terminal and scripting](docs/CLI.md) · [Import](docs/Migration.md) · [Backup and restore](docs/Backup.md) · [Storage and recovery](docs/Storage.md) |
| Pick up where you left off | [Reopen tabs and undo an archive](docs/TabRecovery.md) · [Unread replies](docs/Unread.md) · [Reuse a question](docs/InputHistory.md) · [Recover a file version](docs/FileRecovery.md) |
| Work across chats | [Quote a message](docs/ReplyContext.md) · [Quick reactions](docs/Reactions.md) · [Review waiting requests](docs/PendingRequests.md) · [Look up a command](docs/CommandHelp.md) |
| Customize your desktop | [Reading settings](docs/ReadingSettings.md) · [Chat and project colors](docs/ChatColors.md) · [Favorite models](docs/FavoriteModels.md) · [Show or hide models](docs/ModelVisibility.md) |
| Choose inference and manage context | [Model protocols](src/Hermes.Runtime/README.md) · [Codex](docs/Codex.md) · [Nous Portal](docs/Portal.md) · [Fallback models](docs/Fallbacks.md) · [Context](docs/Context.md) · [Usage and cost estimates](docs/Usage.md) |
| Work with long-running conversations | [Recovery after a gateway restart](docs/GatewayDiscard.md) · [Goals and loops](docs/Goals.md) · [Parallel work](docs/Subagents.md) · [Independent reviews](docs/TerminalBackground.md) · [Mixture of Agents](docs/Mixture.md) · [Recall](docs/History.md) · [Memory and skill review](docs/Learning.md) · [Skill bundles](docs/SkillBundles.md) · [Skill curator](docs/Curator.md) · [Star Map](docs/Starmap.md) · [Trajectories](docs/Trajectories.md) |
| Manage a private turn | [Model and reasoning](docs/ModelOptions.md) · [Input during replies](docs/BusyInput.md) · [Chat usage and context](docs/SessionReports.md) · [Tool groups](docs/ToolControls.md) · [Progress and focus](docs/ToolProgress.md) |
| Choose processing speed | [Speed and possible charges](docs/FastMode.md) · [Service tier accounting](docs/FastAccounting.md) |
| Copy text or attach an image | [Desktop clipboard](docs/Desktop.md#copy-a-reply-or-paste-an-image) · [Terminal clipboard](docs/TerminalClipboard.md) · [Workspace images](docs/ImageAttachments.md) · [Select a response](docs/ResponseSelection.md) |
| Share a reply or a note | [Watch one reply on this device](docs/LiveReply.md) · [Offer a note to a Telegram private chat](docs/Transfers.md) |
| Find a command or inspect the client | [Command picker](docs/TerminalPalette.md) · [Terminal skins](docs/TerminalSkins.md) · [Local diagnostics](docs/Diagnostics.md) · [Installed plugins](docs/PluginInventory.md) · [Nous balance and plan](docs/Billing.md) |
| Check a project | [Instructions](docs/TerminalInit.md) · [Plans](docs/TerminalPlan.md) · [Git changes](docs/GitChanges.md) · [Worktrees](docs/Worktrees.md) |
| Use agent tools | [Workspace references](docs/WorkspaceReferences.md) · [Files, shell and skills](src/Hermes.Tools/README.md) · [Skills Hub](docs/SkillHub.md) · [Python tool calls](docs/Code.md) · [MCP](docs/MCP.md) · [MCP picker](docs/McpPicker.md) · [Web](docs/Web.md) · [Public reader](docs/ReaderTransport.md) · [Images](docs/Images.md) · [Voice](docs/Speech.md) |
| Organize and schedule work | [Projects](docs/Projects.md) · [Board](docs/Board.md) · [Routines](docs/Routines.md) · [Templates and suggestions](docs/Routines.md#templates-and-suggestions) · [Messaging](docs/Messaging.md) · [Connection status and retries](docs/Platforms.md) |
| Integrate another client | [HTTP API](docs/Server.md) · [Webhooks](docs/Webhooks.md) · [Peer agents](docs/A2A.md) · [Gateway client](src/Hermes.Gateway/README.md) · [WebSocket owner and groups](src/Hermes.SessionServer/README.md) |

This project targets the main-branch agent. The separate Scroll branch is excluded. See the [license](LICENSE) and [third-party notices](NOTICE.md).

# Working on the C# port

Open `Hermes.slnx` with a .NET 11 SDK. The solution contains 31 application and library projects, 29 test projects and three executable process fixtures. Shared build settings live in `Directory.Build.props`. See the [build instructions](../README.md#build-and-test) and [verification guide](Verification.md).

## Trace a message

The following example follows a local interactive message from the Avalonia window through to a model response.

1. `Hermes.Desktop/Views/ChatView.axaml` defines the transcript and composer. The active pane has a `ChatViewModel`. `Views/Conversations.cs` reads the draft, handles commands and sends a new local message to `Views/LocalQueue.cs`. The queue checks the user’s selected destination, permissions and cancellation state.
2. `Hermes.Application/AgentHost.cs` owns the profile, session store and shared services. `SendAsync` resolves the session, snapshots settings and prepares the prompt, attachments and tools for this turn. The terminal client calls the same host.
3. `Hermes.Runtime/AgentLoop.cs` asks an `IChatProvider` for an assistant message. The callback stream contains visible text. The final message contains the complete response and any tool requests. The runtime keeps tool requests and their results paired, applies turn limits and accepts steering between model and tool steps.
4. `Hermes.Application/TurnTools.cs` selects and dispatches available tools. An approval request travels through `TurnCallbacks` to the client. A provider request can originate a proposed action but cannot authorize it. Tool results return to the loop.
5. The host writes durable messages to `Hermes.Storage`. The desktop collects updates in a queue and applies them to the owning chat on the Avalonia dispatcher. Changing the active tab does not reroute the response.

A connected chat has a different owner. `Views/Connections.cs` projects events from `Hermes.Gateway` into the UI. The server provides the canonical transcript and submission acknowledgements. In the native server, `Hermes.Server` handles HTTP and credentials while `Hermes.SessionServer` owns WebSocket sessions, viewers and queued prompts. See the [gateway client](../src/Hermes.Gateway/README.md) and [session authority](../src/Hermes.SessionServer/README.md) guides.

## Find the relevant code

All paths below are relative to `src/`.

| Change | Entry points | Focused checks |
| --- | --- | --- |
| Earlier messages | `Hermes.Storage/TranscriptPages.cs`, `Hermes.Gateway/GatewayTranscript.cs`, `Hermes.Desktop/Views/TranscriptNavigation.cs` | Stable cursors, profile scope, body limits, read position and in-flight deltas |
| Local workspace references | `Hermes.Application/WorkspaceReferences.cs`, `ReviewedWorkspaceInput.cs`, `Hermes.Desktop/Views/WorkspaceInputs.cs` | Immutable preview, canceled review, typed input, queue and retry |
| Multi-turn tasks | `Hermes.Application/Automation.cs`, `Goals.cs`, `ChatLoops.cs`, `GoalJudge.cs`, `Hermes.Storage/GoalRuns.cs`, `LoopRuns.cs` | Ownership, cancellation, precharge, report evaluation and crash recovery |
| [Codex chats](Codex.md) | `Hermes.Codex`, `Hermes.Application/CodexChat.cs`, `Hermes.Desktop/Views/CodexSetup.cs` and `Hermes.Cli/CodexCommands.cs` | Profile ownership, executable and process checks, ephemeral identity, isolation, correlated final replies and unknown usage |
| Public model library | `Hermes.Application/ModelHub.cs`, `HubTransport.cs`, `HubInstall.cs`, `HubAssembly.cs`, `Hermes.Desktop/Views/ModelHub.cs` and `Hermes.Cli/ModelHubCommands.cs` | [Public names, immutable revisions](ModelHubMetadata.md), [anonymous requests](ModelHubNetwork.md), bounded disk usage, verified staging and two decisions for split builds. |
| Local CPU model | `Hermes.LocalModels`, `Hermes.Application/LocalModels.cs`, `Hermes.Desktop/Views/LocalModelSetup.cs` and `Hermes.Cli/LocalModelCommands.cs` | Bounded GGUF parsing, available memory, approval changes, process ownership, authenticated readiness, fail-closed routing and cleanup. |
| Provider or model protocol | `Hermes.Runtime/IChatProvider.cs`, `HttpChatProvider.cs`, `ProviderRequest.cs` and `ProviderResponse.cs` | Streaming boundaries, fragmented tool arguments, usage, cancellation, error redaction and fallback before first output |
| Tool | `Hermes.Core/Contracts.cs`, `Hermes.Tools/WorkspaceTools.cs`, `Hermes.Application/Toolsets.cs` and `TurnTools.cs` | Allowed and denied modes, absent approval callbacks, invalid arguments, direct and deferred calls |
| Profile setting | `Hermes.Application/Profile.cs`, `AgentHost.cs`, `Hermes.Desktop/Views/Settings.cs` and `Hermes.Cli/SettingsCommands.cs` | Validation, old profiles, saving versus cancelling, temporary credentials and backup inclusion |
| Transcript or queue | `Hermes.Storage/SessionStore.cs`, `Transcript.cs`, `QueuedInputs.cs` and `Hermes.SessionServer/SessionReceipts.cs` | Transactional state, interruption, replay identity, migration, search and private branches |
| UI | `Hermes.Desktop/App.axaml`, `Views/MainWindow.axaml` and the related partial class in `Views/` | Narrow and wide layouts, themes, persisted drafts, keyboard actions, command cancellation and disposal |
| Messaging, API or routines | `Hermes.Application/MessagingConversations.cs`, `Hermes.Server/HermesApi.cs` and `Hermes.Routines` | Sender scope, revocation, duplicate delivery, unattended permissions and restart behavior |

To extend a tool, check how the catalog is constructed and how a call is executed. Hiding a schema alone does not enforce a permission boundary. Include the relevant surfaces in tests, especially when a feature is also reachable from a delegated, scheduled, API or messaging turn.

## Fast iteration

Use the [Linux client lifetime check](ClientLifetimes.md) to reproduce an operator using a second runtime directory, verify cross-client stop and recover interrupted operations after process death. It creates disposable profiles and uses local fixtures.

On Linux with a trusted static Codex binary and bubblewrap, [check the isolated app-server handshake offline](Codex.md#check-compatibility-offline) before trying a real account. The regular tests use synthetic fixtures.

On Linux with the util-linux `script` command, use `dotnet run --file scripts/CheckGoalRecovery.cs -- PATH_TO_HERMES_CLI` to stop a disposable client during an approved tool and during a goal evaluation. The harness uses a local model fixture. It checks that status and restart do not replay work, then verifies a new approval for resume.

Build the client you are working on, then run its targeted suite. Avoid mixing a Debug restore with a Release build using `--no-restore` because the Avalonia debugger dependency is conditional.

```sh
dotnet test tests/Hermes.Runtime.Tests -m:1
dotnet test tests/Hermes.Application.Tests -m:1
dotnet test tests/Hermes.Desktop.Tests -m:1
dotnet test tests/Hermes.Gateway.Tests -m:1 --filter FullyQualifiedName~SshGatewayTests
```

`Hermes.Desktop.Tests/WindowTests.cs` shows how to inject a deterministic provider. The tests drive actual Avalonia controls, collect rendered frames when requested and use a temporary home. The [MCP picker checks](McpPickerVerification.md) exercise a disposable process and a loopback HTTP peer. The MCP and SSH fixture executables are test helpers. They are separate from the published clients.

See [port coverage](Port.md) before relying on behavior from the Python implementation. New settings, saved data and transport methods need an explicit compatibility decision when they cross these boundaries.

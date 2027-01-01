# Port coverage

This project implements the main-branch Hermes Agent experience in C# on .NET 11. The source reference is [miloszkukla/hermes-agent-scroll, commit 3adeaf6889d7de273a430f43b72c1df0ed474d2e](https://github.com/miloszkukla/hermes-agent-scroll/tree/3adeaf6889d7de273a430f43b72c1df0ed474d2e). The separate Scroll branch is outside the target. Upstream changes after this commit are outside this comparison.

The local agent, Avalonia window, terminal client, storage and server all run as .NET code. A normal chat needs a model endpoint. A running Python Hermes installation is optional. No provider account, model weights, secrets or chat history ship in the distribution.

The [behavioral parity review](Parity.md) traces the highest-impact differences to main’s source, describes the fixes and identifies remaining gaps. The [command comparison](CommandParity.md) covers every built-in slash command on that revision.

## Choose a workflow

| Existing setup | Start here |
| --- | --- |
| New user with a local or hosted model | Launch [Hermes Desktop](Desktop.md), select **Set up a model** and configure the provider. |
| Existing Python Hermes user who wants the original runtime, plugins and data | Choose **Connect to Hermes** and attach to that gateway. It remains responsible for model execution and storage. |
| Existing user moving to the native runtime | [Preview an import](Migration.md) into a fresh profile. Verify the copied history and configure credentials and permissions separately. |
| Existing native agent on another machine | Use a [native backup](Backup.md) to move supported profile data or an authenticated [gateway connection](../src/Hermes.Gateway/README.md) to leave the data in place. |
| Scripts and other applications | See the [CLI](CLI.md), [HTTP API](Server.md), [WebSocket owner](../src/Hermes.SessionServer/README.md) and [peer agent](A2A.md) guides. |

## Functional coverage

| Upstream area | Implemented here | Important differences |
| --- | --- | --- |
| Desktop | Avalonia windows, model setup, agent profiles, conversation tabs and split panes, [named sessions](Desktop.md#name-and-resume-chats), [transcript exports](Desktop.md#save-a-transcript), streamed text, Markdown, inline tool activity, decisions, branching, search, attachments, project folders, file review, terminal, usage, themes, optional tray menu and keyboard controls. | Native layouts and controls. The desktop uses English labels. Minimizing keeps the taskbar entry. HTML is read as inert content. Commands in the terminal panel run separately. |
| Terminal | Interactive editing, multiline input, completion, chat management, slash commands, file arguments, structured output, batch operations and an editor protocol over stdio. | The executable is `hermes-dotnet` to coexist with the original CLI. See [supported syntax](CLI.md). Shell-specific launchers and every original CLI switch are outside this port. |
| Agent | Streaming provider requests, bounded tool rounds, cancellation, clarification, steering, approval prompts, [reviewed queues](TerminalQueue.md), [project plans](TerminalPlan.md), [project instructions](TerminalInit.md), [independent reviews](TerminalBackground.md), [local changes](GitChanges.md), [side questions](Desktop.md#ask-a-side-question), saved plans, [goals and loops](Goals.md), [read-only subagents and live controls](Subagents.md), context selection, summaries and recovery. | No automatic permission escalation. Interactive fallback requests and proposed skill changes require approval. |
| Providers | OpenAI-compatible Chat Completions, Responses and Anthropic Messages, provider presets, model discovery, [Nous device sign-in](Portal.md), [fallbacks](Fallbacks.md) and optional [rate cards](Usage.md). | The protocols are implemented locally. A preset does not guarantee every vendor model or proprietary service works. No bundled cloud credentials, subscription billing integration or general vendor OAuth broker. |
| Local models | [GGUF inspection](LocalTerminal.md), CPU memory estimates, reviewed Linux launch of a selected llama.cpp server and private text chat in both clients. | One existing text model, no automatic downloads, GPU placement, multimodal projector or multi-model router. Existing local HTTP services can be configured independently on all platforms. |
| History | SQLite profiles, paged transcripts, full-text search, archived and pinned chats, lineage, context snapshots, drafts, saved queues, usage, [recall](History.md), Markdown and JSON exports. | Separate native data root. No in-place edits to a Python profile. Import and export cover a documented subset of original records. |
| Agent identity and learning | SOUL, user and agent memory, periodic review offers, a [private proposal inbox](Desktop.md#review-memory-and-skill-proposals), consensual guide creation and updates, [Star Map](Starmap.md), 43 bundled guides, [Skills Hub](SkillHub.md) and local skill packaging. | Skill discovery is platform dependent. Bundled instructions may name external programs. No original Python plugin loader or external Honcho memory service. Optional catalog entries are checked individually. |
| Workspace | [Reviewed references](WorkspaceReferences.md), read, search, write, patch, SQLite previews, images, working directory selection, Git status and diffs, file checkpoints, save an earlier version, background jobs and optional interactive stdin. | The [tool guide](../src/Hermes.Tools/README.md) describes limits. Checkpoints cover file tools in a live session. They cannot roll back shell commands or unrelated changes. |
| Execution | Local shell plus operator-configured Docker or SSH command execution. Optional [Python tool](Code.md) using an explicitly chosen interpreter and a limited callback interface. | The interpreter runs a fresh process with local user privileges. No persistent kernel, full PTY emulator, cloud sandbox fleet or Modal, Daytona, Vercel and Singularity backends. |
| Research and media | [Web search and extraction](Web.md), static page navigation, local reading views, PDF and Office text, image attachments, [image generation](Images.md), [voice recording, transcription, playback and export](Speech.md). | No interactive browser engine, logged-in browser control, password vault, general computer control, video generator, speech wake word or OCR engine. Check supported endpoints and limits in each guide. |
| Integrations | [MCP tools and optional resources and prompts](MCP.md), local approval-aware tool search, [A2A](A2A.md), signed [webhooks](Webhooks.md) and isolated messaging. | Explicit configuration. No automatic plugin installs, original extension runtime or marketplace hosting service. |
| Long-running work | [Board](Board.md) dependencies, comments, assignment and reviewed task runs. [Routines](Routines.md) support schedules, repeats, missed-run choices, reports, an inbox and approved destinations. | Native workers are application or CLI processes. Routines, goals and loops need a running owner. Assignment alone cannot start unattended arbitrary work. |
| Messaging | [Telegram, Discord, Slack, Matrix, Mattermost, Signal, WhatsApp and email](Messaging.md). Sender and route isolation, commands and optional Telegram voice notes. | A subset of the upstream platforms and media formats. Matrix is unencrypted. Signal and WhatsApp need existing bridges. Email uses IMAP and SMTP with restricted plain text. Review the adapter requirements. |
| Transport | Authenticated loopback Kestrel HTTP server, compatible chat and response envelopes, API jobs, queued and steered runs, gateway tickets, reconnect, scoped sessions, optional groups, local CLI attach, authenticated remote servers and OpenSSH attach. | One administrative trust domain per API key. The server implements the [listed routes](Server.md). Existing remote installations are managed by their operator. |
| Training data | [Trajectory export, generation and compression](Trajectories.md), including preservation of tool-call pairs. | No GPU training system, hosted dataset jobs, research benchmarks or original monorepo test harness. |

## Design

- **Hermes.Desktop** uses Avalonia 12, compiled XAML bindings, view models, native dialogs, vector-drawn charts, virtualized transcripts and a UI-thread queue for updates. **Hermes.Cli** uses the same profile and model runtime. Neither embeds Electron or a browser shell.
- **Hermes.Application** owns profile settings and the operator interaction contract. **Hermes.Runtime** converts provider traffic to **Hermes.Core** messages and runs each tool loop. The host writes the prompt and tool-call records before their associated actions. An interrupted or uncertain submission is never silently resubmitted by a restored queue.
- **Hermes.Storage** manages transcripts and local search. **Hermes.Context**, **Hermes.History**, **Hermes.Learning** and **Hermes.Starmap** build views of that data. Compression changes what a future request contains while retaining visible source rows.
- **Hermes.Gateway** connects to an agent owner. **Hermes.SessionServer** implements a native owner. **Hermes.Server** exposes HTTP and WebSocket entry points. A credential grants access only to registered API sessions in the selected profile. Local copies of a shared conversation need an explicit private branch for new messages.
- **Hermes.Migration** reads selected source formats. **Hermes.Backup** produces reviewed native snapshots and restores into a new profile with reduced permissions. Treat both original histories and archives as private, unencrypted data.

## Distribution boundaries

The supplied desktop and terminal packages target Linux x64, Windows x64 and macOS arm64. Mobile apps, the Electron and web clients, browser and IDE extensions, hosted dashboards, platform installers, signing, notarization and automatic self-update are outside this delivery. The build script supports additional desktop runtime identifiers. See [verification](Verification.md) for what was actually run, simulated or inspected.

The project includes original source attribution and redistribution notices in [NOTICE.md](../NOTICE.md).

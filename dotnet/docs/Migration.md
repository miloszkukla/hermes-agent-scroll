# Import an agent profile

The .NET app can copy selected data from Hermes Agent, OpenClaw, Claude Code, Codex CLI or Cursor into a **new native profile**. Keep the original home for the source app and any data the importer leaves behind. This import runs locally in .NET and needs no Python installation or importer plugin.

Only import a home you trust. Identity, memory, skills and conversation text can influence later model behavior. Review them before sending the first request. The importer never runs source hooks, commands or scripts, signs into a provider or sends a prompt.

## Desktop

1. Switch to this device if you are connected to a gateway.
2. Open **Agents** and choose **Import an agent profile…**.
3. Select the home or backup folder of the agent you want to import. For Hermes, choose the folder containing `config.yaml`, `SOUL.md` or `state.db`. For OpenClaw, choose the home containing `openclaw.json` or the workspace directories. For Claude Code, Codex CLI and Cursor, choose the folder containing the global instructions or skills.
4. Check **Source**, choose a new agent name and select which data to copy. Click **Preview**. Saved conversations are available for Hermes sources only.
5. Check the destination, model, item counts and warnings. Choose **Import profile** to create the profile. You can then switch to it and review Settings.

## Hermes CLI import

From the .NET solution directory, preview a migration into a new agent named `imported`.

```bash
dotnet run --project src/Hermes.Cli -- migrate "$HOME/.hermes" --name imported
```

Review the report. Repeat the command with `--apply` to import the current selection. Each invocation performs a fresh preview and the apply step verifies it again before writing the new profile.

```bash
dotnet run --project src/Hermes.Cli -- migrate "$HOME/.hermes" --name imported --apply
dotnet run --project src/Hermes.Cli -- -p imported sessions list
```

With an installed CLI use `hermes-dotnet migrate SOURCE --name NAME`. Supply `--home ROOT` before `migrate` to choose another native root. The destination is `ROOT/profiles/NAME` and must be unused. Existing profiles cannot be overwritten. Use `--json` for a machine-readable report.

Add the same exclusions to both commands. For example, `--no-identity --no-memory --no-skills --no-provider` imports only conversations.

| Exclusion | Selected source | What transfers |
| --- | --- | --- |
| `--no-provider` | `config.yaml` | Supported model, provider, API protocol, context size, reasoning effort and turn limit |
| `--no-identity` | `SOUL.md` | Identity text |
| `--no-memory` | `memories/MEMORY.md` and `memories/USER.md` | Notes and user preferences, preserving entry boundaries |
| `--no-skills` | `skills/NAME/SKILL.md` and `skills/CATEGORY/NAME/SKILL.md` | Unique, compatible Markdown guides with valid headers |
| `--no-sessions` | `state.db` and its write-ahead log when present | Visible sessions, branches, dates, usage, pins, archives, tool calls and responses |

Preview checks the selected messages as well as the session count. An invalid row stops migration before a new profile is created. For direct imports, compaction, rewind handling and recovery steps, see [Conversation storage and recovery](Storage.md).

## OpenClaw import

Select a single OpenClaw home explicitly. The first command previews the default agent. The second repeats the preview and imports it into a new native profile named `bridge`.

```bash
dotnet run --project src/Hermes.Cli -- migrate openclaw "$HOME/.openclaw" --name bridge
dotnet run --project src/Hermes.Cli -- migrate openclaw "$HOME/.openclaw" --name bridge --apply
```

The installed CLI also accepts `hermes-dotnet migrate openclaw --source PATH --name bridge`. The same `--home ROOT`, `--json` and exclusion flags apply. For a Hermes source directory literally named `openclaw`, use `migrate ./openclaw --name bridge`.

The importer reads the first available configuration in the order `openclaw.json`, `clawdbot.json`, `moltbot.json`. A home containing only a conventional workspace or managed skills needs no configuration file. When present, the file must be a JSON object with unique keys. Comments and trailing commas are accepted. Other JSON5 syntax, includes and variable expansion are unsupported. Even with `--no-provider`, the file selects the workspace and identifies credential literals to mask in Markdown.

If `agents.list` exists, the importer chooses the first agent marked `default`, then `main`, then the first listed agent. A configured workspace must be an ordinary subdirectory of the selected home. A path beginning with `~/.openclaw/`, `~/.clawdbot/` or `~/.moltbot/` is resolved within that home, so an offline backup can be used. External workspaces are skipped. Without a configured path, named agents use `workspace-AGENT_ID`. The main agent uses the first available directory in the order `workspace`, `workspace.default`, `workspace-main`.

| Exclusion | Selected OpenClaw source | What transfers |
| --- | --- | --- |
| `--no-provider` | Selected agent's model or `agents.defaults.model` and its provider definition | A supported primary `provider/model`, API protocol, context size, output limit, reasoning effort and turn limit |
| `--no-identity` | Workspace `SOUL.md` | Identity text |
| `--no-memory` | Workspace `MEMORY.md`, `memory/*.md` and `USER.md` | Long-term notes followed by daily notes in filename order, with user notes kept separately |
| `--no-skills` | Workspace `skills/`, home `skills/`, then workspace `.agents/skills/` | The first compatible guide for each name under `skills/openclaw-imports/NAME/SKILL.md` |

Memory entries separated by a line containing `§` retain their boundaries. Each additional daily file starts a new entry. Identical entries are kept once after redaction and newline normalization. The preview counts the resulting memory files, up to two. The importer refuses more than 4,096 daily Markdown files or a merged file above 256 KiB. If needed, use `--no-memory` and review the original notes separately.

Model selection accepts a string or an object with `primary`. An unqualified model needs a single declared provider. The importer keeps a nested model ID such as `anthropic/example` in `openrouter/anthropic/example`. It maps `thinkingDefault` to low, medium or high effort and converts positive `timeoutSeconds` to one tool round per ten seconds, bounded to 1–200 rounds. A model's supported context and output limits transfer when valid. Check the preview and the new agent's Settings before sending requests.

OpenClaw conversation logs, `AGENTS.md`, workspaces outside the selected home, cross-project guides in the current user's home, provider fallbacks, custom remote endpoints, integrations and approvals stay in the source. Credentials and secret references are never resolved or transferred as settings. No `--migrate-secrets` mode is available. The native importer implements these mappings directly and does not install or run the upstream importer plugin.

## Claude Code, Codex CLI and Cursor

Select one local home or backup explicitly. These previews read text from the chosen folder only. Replace the example paths with your own paths.

```bash
hermes-dotnet migrate claude-code ./backup/.claude --name writing
hermes-dotnet migrate codex --source ./backup/.codex --name development
hermes-dotnet migrate cursor ./backup/.cursor --name review
```

Check the source, destination, entry count and warnings. Repeat the selected command with `--apply`. The CLI accepts either a positional path or `--source PATH` after the agent name. A Hermes backup whose directory happens to share a name with an agent can be selected with a path such as `./codex`.

| Source | Global instructions | Additional memory | Skill destination |
| --- | --- | --- | --- |
| Claude Code | `CLAUDE.md` | None | `skills/claude-code-imports/NAME/SKILL.md` |
| Codex CLI | `AGENTS.md` | `memories/*.md` | `skills/codex-imports/NAME/SKILL.md` |
| Cursor | `AGENTS.md` | `rules/*.md` and `rules/*.mdc` | `skills/cursor-imports/NAME/SKILL.md` |

Global instructions become entries in `memories/MEMORY.md`. This is why a preview may show instructions and no identity file. Additional notes follow in filename order. Each file starts a new entry and a line containing `§` separates entries inside a file. Exact duplicates are kept once after redaction and newline normalization. Hidden files, nested directories of notes and project histories are excluded.

**Cursor rules become profile-wide memory.** The importer discards the opening metadata block of each `.mdc` file, including its file filters. A rule with an unfinished metadata block is skipped with a warning. Exclude rules that are safe only for one project or file type.

- Use `--no-identity` to skip global instructions. Use `--no-memory` to skip additional Codex notes or Cursor rules. Combine both with `--apply` to import skills alone.
- Use `--no-skills` to skip skill guides. Claude Code and Codex CLI use `skills/NAME/SKILL.md`. Cursor can also nest a skill under category folders. Categories are flattened and the first compatible guide for a name wins. Review references to resources omitted from the import.
- Guides must use a supported Markdown header with a matching name and a description. Scripts, slash commands, credentials, permissions, MCP settings, provider configuration and sessions are excluded. There is no automatic source discovery, background sync or overwrite mode.

The importer checks up to 4,096 files in the selected notes directory and up to 4,096 skill directories. Cursor skills may be nested up to 16 directories below `skills/`. Merged memory must fit in 256 KiB. Reduce the selection or deselect an oversized section before importing.

## Boundaries and checks

- Supported named providers use the native endpoint and key variable. Simple loopback endpoints for local models can also transfer. Custom remote gateways, unsupported authentication modes and ambiguous provider selection need manual setup. Subscription routes are never converted automatically into a billed API route.
- The importer excludes `.env`, authentication stores, credential fields, custom headers, gateway grants, schedules, hooks, plugin code, MCP servers, skill scripts and supporting resources. Configure each required provider key separately in the new environment. Check whether a skill relies on files that were excluded.
- Recognition of secrets inside arbitrary text is imperfect. The importer masks recognizable credentials in selected text and excludes original system and developer prompts, working directories, private reasoning and binary attachments from session migration. Treat all conversation and profile files as private.
- A preview creates no profile. When sessions are selected, the importer reads a private temporary copy of the database and WAL. SQLite can rebuild its shared index there without touching the original home. Allow enough temporary disk space for that copy. The importer removes it after inspection.
- Selected files are checked for changes and links. If a link is rejected, choose the actual source directory. If the database is changing or has an outstanding rollback journal, close the original app cleanly and preview again. No repair is attempted on the original files.
- Configuration is limited to 1 MiB, each Markdown file to 256 KiB and all selected configuration and Markdown to 64 MiB combined. Unsupported YAML tags and aliases are excluded. Session rows are streamed into a staged native database.
- The app publishes the new profile by renaming a staging directory only after import succeeds. A cancelled or failed import leaves no partially populated profile.

## Verification

Run `dotnet test tests/Hermes.Migration.Tests` and `dotnet test tests/Hermes.Storage.Tests`. Tests cover profile isolation, live WAL and archived history, changed inputs, links, provider settings, credential exclusions, rollback and restart. OpenClaw fixtures cover legacy layouts, default-agent selection, duplicate guides, daily notes and rejected endpoints. CLI preview and apply were also checked against a sample home produced by upstream Hermes Agent on `main` and a synthetic OpenClaw home. Both sources retained their checksums.

Claude Code, Codex CLI and Cursor tests use temporary synthetic homes. They check per-section selection, source checksums, secret masking, duplicate guide names, Cursor metadata removal, unsupported files and source changes between preview and publication. A separate Release CLI process also previewed and imported each fixture, rejected duplicate destinations and verified the source checksums.

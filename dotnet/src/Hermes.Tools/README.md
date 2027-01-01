# Workspace tools

Create one `WorkspaceTools` per chat. Its `Definitions` and `ExecuteAsync` use the same registry. Dispose it when the chat closes or before replacing it after a change of access mode, workspace, profile, terminal configuration or vision support. The host can further restrict the tools it exposes.

| Available when | Tools |
| --- | --- |
| The host enables profile tools | `skills_list`, `skill_view`, `todo_list` |
| The host also supplies an approval handler | `memory`, `skill_manage` |
| A workspace directory exists | `read_file`, `search_files` |
| The selected model accepts images and the host enables vision | `vision_analyze` in the workspace |
| The host supplies a workspace and an approval handler | `write_file`, `patch`, `terminal`, `process_manage` |

Read results and selected images can be sent to the configured model. Choose a project directory that you are comfortable sharing. File tools reject paths outside it, links and reparse points, the profile tree, and common credential locations such as `.ssh`, `.env` and `*.pem`. Windows, Linux and macOS also reject multiply linked files and special files. Text and diagnostic results use pattern-based redaction, which cannot identify every secret. Choose trusted projects. These checks do not isolate the process from a malicious local user who can change the filesystem during a call.

## Find tools on demand

Open **Settings → Tools** and enable **Offer tools through search**, or run `hermes-dotnet config set tool-search true`. The setting is off by default. In an interactive **Ask** turn, Hermes can then replace enabled Kanban and MCP tool schemas with three discovery tools. A short list of names and descriptions is included when it fits the context budget. Other enabled tools stay directly available. If there are no deferred tools, the three discovery tools are omitted.

The catalog comes from this turn’s filtered tool list. Search and description run locally. Neither operation grants access, starts a new connection, or invokes the listed tool. MCP discovery still uses the configured connections and their normal permissions. A new turn rebuilds the catalog. A tool mentioned in an earlier message may no longer be available.

### Example

1. Ask `tool_search` for a capability. Each query gets an ordered group of names in `results`. The shared `tools` map holds descriptions and required parameters. A `loaded` result means the model should call the named tool directly. Exact names can skip search.

   ```json
   {"queries":["list kanban tasks"],"limit":5}
   ```

2. Use `tool_describe` for the full input schema. The result groups definitions by name and reports missing or unsupported tools separately.

   ```json
   {"names":["kanban_list"]}
   ```

3. Send one request through `tool_call`. The example asks for up to five tasks. Review the normal Kanban approval before allowing the request. The dispatcher returns the underlying result and attachments. A denial applies to that request.

   ```json
   {"calls":[{"name":"kanban_list","arguments":{"limit":5}}]}
   ```

### Limits and validation

- Search accepts up to seven queries of 256 characters each and returns up to 25 matches per query, default five. Ranking uses names, service names, descriptions and parameter names. The bridge warns after three consecutive queries with no new results and stops accepting further searches for that turn after six. Description accepts ten names. Both fields also accept a single string.
- Only a currently deferred exact name can be invoked. Calls cannot target the bridge, an already loaded tool or an absent tool. Local and MCP invocations are limited to one per request. There is no hosted connector batch service. Duplicate JSON keys, malformed Unicode, ambiguous envelopes, nesting beyond 32 levels and calls over 256 KiB are rejected. Catalog replies are limited to 256 KiB.
- For compatibility, `tool_call` also accepts one `name` and `arguments` pair directly, or a JSON-encoded call list or arguments object. Missing, blank or null arguments become an empty object and still undergo schema validation. Use the array form above for new requests.
- Validation checks ordinary JSON types, required and additional properties, arrays, length and numeric limits, enumerations, literal values, bounded .NET non-backtracking patterns and `allOf`, `anyOf`, `oneOf` and `not`. Local references beginning with `#/$defs/` or `#/definitions/` are supported. Remote or recursive references, unsupported constraints and excessive validation work prevent dispatch. Numbers checked against a schema must fit an exact .NET decimal. The validator never retrieves external schemas or applies defaults. Invalid arguments report the field path and failed constraint when available.
- For host integration, construct `ToolBridge` once per turn after applying permissions. Pass an explicit `deferTools` list of exact names to replace the library defaults. An empty list keeps all tools direct. Without a list, the library selects the upstream built-in defaults and `mcp__` names. Pass `Definitions` to the model. Check `Available` again in the underlying dispatcher, including all normal approval steps. `ToolCallEnvelope.TryUnwrap` only parses syntax and cannot authorize a call.

## Read and edit

- `read_file` reads UTF-8 or byte-order-marked UTF-16 files up to 8 MiB. It accepts a one-based `offset` or a negative number for the last N lines. Each page defaults to 2,000 lines and is capped at about 100,000 characters. Continue at `next_offset` when present. The `hint` field explains empty files, oversized lines or offsets beyond the last line. Paired Git conflict markers in the returned range produce `conflict_blocks` and an `_hint` to resolve them. Reading a directory lists up to 1,000 entries.
- DOCX, XLSX, PPTX, ODT, ODS, ODP and IPYNB reads return extracted text. This includes cached spreadsheet values and plain notebook output. No macro, formula or notebook code runs. PDF reads extract the text layer of an unencrypted PDF up to 4 MiB, 64 pages and 300,000 characters. Layout, media and OCR are outside this reader. The reader limits decompressed XML to 8 MiB per part and 16 MiB in total. Extracted text is capped at two million characters.
- Closed SQLite files ending in `.db`, `.sqlite` or `.sqlite3` can return a schema preview. The normal workspace restrictions, 8 MiB limit and line pagination apply. See [SQLite previews](#sqlite-previews).
- `search_files` accepts a .NET non-backtracking regular expression for content or a glob with `target` set to `files`. Filename search also finds matching directories, including empty ones. Results use workspace-relative paths. If a time, size or result limit interrupts the search, narrow the path or use the next offset.
- `vision_analyze` accepts local PNG, JPEG, GIF and WebP files up to 5 MiB and 24 megapixels. The optional region is `[left, top, right, bottom]` in source pixels. The tool re-encodes a single image, up to 2,048 pixels on the longest side, before sending it to the conversation.
- `write_file` can create parent directories after approval. For an existing file, read every page of the current version in this chat. Overlapping pages, negative offsets and out-of-order reads count. Clipped, redacted and extracted views cannot authorize a whole-file replacement. A `stale_write_blocked` response means you need a fresh complete read or a targeted edit. Each chat tracks at most 1,000 paths with 256 disjoint ranges per file.
- `patch` accepts an exact `old_string` and `new_string` at a path, or a V4A patch body containing add, update, move or delete operations. Exact replacements must be unique unless `replace_all` is true. If exact matching fails, the tool checks for one whole-line block with consistent indentation, trailing spaces or line-ending differences. It can remove consecutive `N|` prefixes copied from `read_file` when their positions still match and the file has no numbered lines of its own. A note explains any fallback in the approval and result. Repeated or ambiguous blocks need more context.

Both tools request approval for the actual diff, check again for intervening edits and verify the bytes after saving. A verified patch preserves a complete read through updates and moves. Editing an unread region does not grant permission to overwrite the rest of the file. Hermes stages each file beside its destination and rechecks the approved state before replacement. If a batch fails, recovery checks each earlier write independently and skips changed or unsafe paths. The error reports incomplete recovery. Inspect the affected files before retrying. These checks cannot prevent a competing process from changing a path at the last instant, and a crash can leave a partially applied batch.

If a file changed since the last read, a targeted patch can still match the current text. The approval and result flag that change with a warning. Check the proposed diff for outside edits before allowing the patch. The `_warning` field identifies affected paths or their count for a large batch. Changes during approval always stop the edit.

Save only real file content. The tools reject a copied numbered page, text written as an Office or OpenDocument container, and SQLite journal or shared memory files. They also reject overwriting existing PDFs and recognized binary formats with text. Plain text that intentionally contains numbered rows is supported.

Before approval, Hermes parses the final proposed `.json`, `.yaml` and `.yml` files locally. Invalid syntax in any file stops the entire patch. Read the file again before retrying a rejected replacement. Custom YAML tags, aliases and multiple documents are accepted without constructing objects. Existing bare JSON `NaN` or `Infinity` values can survive an unrelated edit. New ones are rejected. The checks do not apply to `.jsonc` or `.json5` and never start project tools, scripts or language servers.

### SQLite previews

Use `read_file` with `{"path":"catalog.sqlite"}` on a standalone snapshot. A result with `extracted_document` set to true might contain the following lines.

```text
1|SQLite schema and row counts
2|items (2 rows)  id INTEGER, name TEXT, amount NUMERIC
3|tags (0 rows)  label TEXT
```

Table and column names, SQLite type affinities and counts can reach the model. The preview omits row values, raw SQL, default expressions, hidden and generated columns, indexes, views and triggers. It accepts short ASCII identifiers made of letters, digits and underscores with a nonnumeric first character. Suspicious names are skipped. Names can still reveal private information. A preview never authorizes an edit.

Hermes reads the file into a private buffer and opens only that copy through SQLite in read-only mode. It checks consistency, limits SQL work and stops a long query at the next progress check after two seconds. A preview includes up to 64 tables, 64 columns per table and 32,768 characters before line numbering. An omission notice flags skipped columns, names or tables.

Use a closed, consistent database in rollback-journal mode. Hermes refuses files already open in this process, linked files, WAL mode, journal or shared-memory sidecars, malformed or encrypted data, virtual tables and schemas exceeding the reader's limits. No journal is replayed. A snapshot of a database being changed by another process can be incomplete. Export a separate copy before reading it. Filename search can locate databases. Content search skips database and sidecar extensions even when a file contains plain text.

### Search examples

The `path` field selects the search root. Globs with a slash are relative to that root. A bare name or extension matches at any depth. Use forward slashes in globs, including on Windows.

| Request | Scope |
| --- | --- |
| `{"target":"files","pattern":"src/*.cs"}` | C# names directly in `src` |
| `{"target":"files","pattern":"src/**/*.cs"}` | C# names in `src` and all its visible descendants |
| `{"target":"files","path":"src/","pattern":"./*.cs"}` | C# names immediately under the selected folder |
| `{"target":"files","pattern":"tests/"}` | Directories named `tests` at any depth |
| `{"pattern":"TODO","file_glob":"*.{cs,axaml}"}` | Text matches in C# and Avalonia markup files |
| `{"pattern":"version","path":".config/"}` | Visible descendants of an explicitly selected dot directory |

`*` and `?` stay within one path segment. A whole `**` segment spans directory levels. Brackets allow ranges such as `page[0-9].md`. Braces accept up to 16 literal alternatives. A trailing slash selects directories in filename searches. Use `path` for directories when searching content.

Broad searches omit hidden entries and common generated directories. An explicit safe file or subfolder can be searched directly. Credential, profile, link and workspace restrictions always apply. No hidden file contents are scanned to generate hints.

Common `.gitignore` rules apply from the workspace down, including to explicit subfolders. Initial slashes anchor a rule to the declaring directory. A trailing slash restricts it to folders. Later `!` rules can restore files in directories still being traversed. A skipped directory cannot re-include its children. The reader accepts 64 KiB per ignore file, up to 512 inherited rules and 1,024 characters per pattern. If it cannot safely read or interpret the rules for a subtree, the result reports that omission.

### Patch example

These arguments change one unique line in a workspace file.

```json
{"path":"notes.md","old_string":"Status pending","new_string":"Status ready"}
```

## Undo a file edit

Each successful `write_file` or `patch` saves one checkpoint in the current chat. A multi-file patch is one edit. The private in-memory history holds at most 20 checkpoints and 16 MiB of original file bytes per chat. It drops the oldest entries first and clears the saved bytes when the session is disposed. No snapshot files are written to the workspace or profile. Hosts can disable capture with `checkpoints: false` when constructing `WorkspaceTools`.

The operator can inspect `WorkspaceTools.Checkpoints` in newest-first order. `UndoAsync` targets the latest edit. `RestoreAsync` takes a checkpoint ID and includes every edit since that checkpoint. The model cannot invoke either operation or read snapshots. Review the combined diff before confirming. The restore verifies the workspace, parent folders, file identities, modification times, contents, Unix permissions and history again after confirmation. A missing workspace, a linked ancestor or a hand edit between checkpoints stops the restore. A replacement from another chat or editor can block undo even when its bytes match. Inspect the earlier version and save a separate copy to recover your text in that case.

Restoring an edit can remove newly created files or bring back moved and deleted files. It leaves directories, chat history and unrelated files alone. Successful restoration consumes the selected checkpoints. Changes made through a shell, an external editor, MCP or a profile tool are outside this history. Closing the host or replacing the chat’s tool instance discards the history.

An operator can separately [keep one earlier text version](../../docs/FileRecovery.md) in the private profile after reviewing its contents. Retained versions support comparison and copying to a new path. Only live checkpoints support in-place restoration.

### Inspect one file or save a previous copy

The local operator can call `WorkspaceTools.FileHistory()` for all retained changes or pass a project path to list just that file. Each entry identifies one checkpoint and one path. A move has a deletion at the old name and a creation at the new name. Results are newest first.

```csharp
if (tools.FileHistory("notes.md").FirstOrDefault(entry => entry.ExistedBefore) is { } change)
{
    var version = await tools.InspectFileAsync(change.CheckpointId, change.Path, token);
    // Show version.BeforeText and, when available, version.AfterText and version.Diff locally.
    var result = await tools.SaveVersionAsync(change.CheckpointId, change.Path, "notes-earlier.md", approve, token);
}
```

`InspectFileAsync` returns the exact earlier text. A null side means the file did not exist, while an empty string represents an empty file. To produce the comparison without keeping a second snapshot, Hermes checks the next edit’s original bytes or the current file against the recorded file identity, modification time, content fingerprint and Unix permissions. When a later version cannot be verified, `AfterAvailable` is false and both `AfterText` and `Diff` are null. The saved earlier text remains available.

**Keep historical text local.** It may contain sensitive information. The text and diff are excluded from default JSON serialization and the history operations are unavailable to the model. Inspecting a file or saving a copy does not authorize the model to replace either file.

`SaveVersionAsync` requires a retained version that existed before the edit and a different, unused workspace path. Review the destination and full creation diff before approving. The existing limit of 262,144 characters per diff applies. Hermes rechecks history and path restrictions before writing, verifies the copied bytes, and never overwrites an existing destination. The copy preserves encoding, byte order mark and line endings. On Unix its permissions allow only owner reads and writes. The new file is visible to workspace tools and receives its own undo entry. Normal checkpoint eviction still applies.

## Run one foreground command

**The default local terminal runs a shell under your account.** The workspace determines the starting directory. The command can still access other files, programs, stored credentials and the network with your privileges. Review every command, including programs or scripts it invokes. Deny a command when its effects are unclear.

With a workspace containing `sub/input.md`, the following arguments print its contents on Linux and macOS using `/bin/sh`.

```json
{"command":"cat input.md","workdir":"sub","timeout":15}
```

On Windows the command runs in `cmd.exe`.

```json
{"command":"type input.md","workdir":"sub","timeout":15}
```

The approval shows the shell, directory, full command and timeout. Each invocation starts a fresh process. The default time limit is 180 seconds, with a range of 1–600 seconds. Foreground commands receive end-of-file immediately. Pseudo-terminals are unsupported. Cancellation requests process-tree cleanup. Deliberately detached processes can outlive a shell.

The child inherits selected path, user, locale, system and temporary-directory variables. Other environment variables, including provider API keys, are omitted. Shell programs can still read files available to your account.

The result includes `output`, `exit_code`, `timed_out` and `truncated`. Standard output and standard error are capped separately at 50,000 characters, then joined in that order. A nonzero exit status marks the call as an error while preserving diagnostics.

## Track a background command

Set `background` to true to return a job ID immediately after an approved launch. This example uses the same workspace as above. On Windows use `type input.md` for the command.

```json
{"command":"cat input.md","workdir":"sub","timeout":15,"background":true}
```

Use the returned `session_id` in the same chat with `process_manage`. The ID refers to the job. A numeric operating system process ID cannot be used to control another process.

| Action | Behavior |
| --- | --- |
| `list` | List this chat’s jobs and recent output. No ID required. |
| `poll` | Read the status and the latest 1,000 output characters. |
| `log` | Read up to 2,000 lines. The default is the last 200. Supply `offset` of zero to start at the first retained line. |
| `wait` | Wait up to `timeout` seconds, default 30. A wait timeout leaves the command running. Its launch deadline still applies. |
| `kill` | Stop the tracked process tree and return its last output. |
| `write` | Send `data` as UTF-8 text with no newline. Requires an open input pipe and approval. |
| `submit` | Send `data` followed by one line feed. Omit `data` to submit a blank line. Requires approval. |
| `close` | Close standard input after approval. The process can continue running and producing output. |

For example, replace the placeholder with the job ID.

```json
{"action":"log","session_id":"JOB_ID","offset":0,"limit":2}
```

The chat can run four background commands concurrently. It keeps up to eight completed jobs in memory, with a rolling tail of 50,000 characters per stream. Use `exit_code` and `completion_reason` to check the final outcome. Cancelling the launching turn stops its jobs. Closing the host or disposing the chat’s tools stops tracked jobs and discards their logs. A new process cannot resume them. Jobs do not create follow-up turns.

### Send input to a local job

Background jobs receive end-of-file at launch by default. To keep a local input pipe open, set both `background` and `interactive` to true. This works for programs that read standard input without a terminal. Full-screen interfaces and programs that require a PTY may fail or buffer their output. Docker, SSH and Python tool callbacks do not offer interactive jobs.

The following example uses `cat` on Linux or macOS. Start it with `terminal`.

```json
{"command":"cat","background":true,"interactive":true,"timeout":120}
```

Check `stdin_open` in the launch, list or poll result. Send the following `process_manage` calls separately, replacing `JOB_ID` each time. The program prints `Hello world` followed by a newline and exits on end-of-file.

```json
{"action":"write","session_id":"JOB_ID","data":"Hello "}
{"action":"submit","session_id":"JOB_ID","data":"world"}
{"action":"close","session_id":"JOB_ID"}
{"action":"wait","session_id":"JOB_ID"}
```

**Review each transfer.** A program may treat input or end-of-file as an instruction to execute a command. The approval identifies the original command with likely secrets masked. Previous text since the last newline appears alongside the exact proposed input in JSON quotes. Never submit passwords, keys or other secrets. Programs can echo data into logs or model-visible output. A successful write confirms delivery to the pipe, without confirming that the program processed it.

- Use visible UTF-8 text, tabs and line breaks. Each transfer is limited to 16 KiB including the newline added by `submit`. The total limit is 256 KiB per job. Input can still be closed after reaching the limit.
- Only one input request can be pending per job. A denial or cancellation during review sends nothing. If an approved transfer blocks for five seconds or is cancelled mid-write, Hermes stops the job. Some bytes may already have reached it. Check the output before retrying.
- Closing input is permanent for that job. It leaves the original command deadline in force. Use `kill` to stop the process.

## Run in Docker

Choose Docker in settings to run each approved command in a fresh Linux container. Supply a trusted, locally installed image with `/bin/sh`. Prefer a pinned image digest. The client never pulls an image or falls back to local execution. The profile’s `settings.json` accepts this optional setting.

```json
{
  "docker": {
    "image": "alpine:3.20",
    "executable": "/usr/bin/docker",
    "allowNetwork": false,
    "writableWorkspace": false
  }
}
```

Omit `executable` to check standard installation paths. If supplied, use the absolute path to the trusted Docker CLI binary outside the workspace and profile. Symlinks are refused. The client uses a temporary configuration and the local Engine endpoint at `/var/run/docker.sock` or the Windows `docker_engine` named pipe. It ignores inherited contexts, credentials and proxy variables. Setting `docker` to `null` restores the local terminal.

**The image can read the entire selected project**, including hidden files and version control data. Review the project before granting access. The only host bind mount maps this folder to `/workspace`, read-only by default, with [recursive mounts disabled](https://docs.docker.com/engine/storage/bind-mounts/#recursive-mounts). Use a Docker version supporting `bind-recursive=disabled`. Workspace validation runs before and after approval. It rejects the profile tree, links, common credential locations, and on Linux and macOS, special files and hard links. Each scan allows 100,000 entries and 15 seconds. Select a smaller directory if needed.

The container uses a non-root identity, drops capabilities, prevents new privileges, and limits resources to one CPU, 1 GiB of memory and 128 processes. Its root filesystem is read-only, with a writable 128 MiB temporary directory at `/tmp`. Networking is disabled. Only an operator can allow bridge networking or workspace writes. Each approval displays both choices. Enabling them can expose project data or allow persistent host file changes. Terminal writes have no undo snapshots.

Foreground and background jobs use the same time and output limits as the local terminal. Normal exits use automatic removal. On timeout, cancellation, stop or shutdown, the host requests forced removal of that job’s unique `hermes-job-…` container. After a crash or daemon outage, check for leftover containers before resuming.

## Run over SSH

The optional SSH terminal sends each approved command to one operator-selected host. The remote account needs a POSIX login shell and `/bin/sh`. Keep a local workspace selected for tool access. File tools still operate on that local folder. Hermes never mounts, copies or synchronizes its files over SSH.

Use the SSH settings or set the profile’s `ssh` field. The following example uses a reserved example host and the local SSH agent. Replace the values with your own trusted destination and file paths.

```json
{
  "ssh": {
    "host": "build.example.invalid",
    "user": "runner",
    "remoteDirectory": "/srv/project",
    "port": 22,
    "identityFile": null,
    "knownHostsFile": "/home/operator/.ssh/known_hosts",
    "executable": "/usr/bin/ssh"
  }
}
```

- Set either `ssh` or `docker`. Leave both unset or `null` to use the local terminal. SSH failures never fall back to a local shell.
- Preconfigure a trusted host key in the selected `known_hosts` file through your usual administration process. The default is the existing `~/.ssh/known_hosts`. [OpenSSH strict checking](https://man.openbsd.org/ssh_config.5#StrictHostKeyChecking) rejects unknown or changed host keys. The client cannot enroll a new host or update the file.
- For agent authentication, load the appropriate identity in your local agent before starting Hermes. On Unix an existing `SSH_AUTH_SOCK` is required. Alternatively, set `identityFile` to the absolute path of a key usable without a prompt. In that mode the client disables the agent. Keep Unix private key permissions restricted to the owner. Never put private key contents or passwords in settings.
- Omit `executable` to check standard OpenSSH installation paths. Keep the executable, agent socket, identity and trust files outside the workspace and profile. Use absolute local paths without links. The [OpenSSH client](https://man.openbsd.org/ssh.1#F) skips client configuration files. It does not use host aliases, proxies, forwarded agents, interactive authentication, port forwarding or a pseudo-terminal.

Choose `~`, a path under `~/`, or an absolute remote starting directory. The model may request a relative POSIX subdirectory. For example, `{"command":"pwd","workdir":"src","timeout":15}` starts in `/srv/project/src` with these settings. The starting directory does not constrain the remote account’s privileges. Review the destination, directory, full command and timeout in every approval.

**Stopping the SSH client may leave work running on the server.** Local timeouts, cancellation, background stops and host shutdown terminate the tracked client. Check the remote system separately if the command may have started a persistent process. The same per-stream output limits and chat-scoped job controls apply as for local commands.

## Profile data

Memory uses `memories/MEMORY.md` and `memories/USER.md`. A section sign on its own line separates entries. The respective budgets are 2,200 and 1,375 characters. Memory edits apply as a batch to one target with one approval. Saved entries and a skill index can appear in future model prompts.

The distribution includes 43 read-only guides from upstream and their available Markdown and YAML resources. The catalog filters by declared platform. Some guides refer to separate software, scripts, services or integrations that this port does not include. A matching local `skills/[category/]name/SKILL.md` takes precedence. The YAML header must include the folder name as `name` and a short `description`. Skill reads never run scripts. Removing a local skill moves its folder to `trash/skills` inside the profile.

The profile keeps skill usage counts, origin and edit timestamps in `skills/.usage.json` for the activity graph. A guide activated for a turn counts as a use. Listing skills and reading them for review leave the counters unchanged. Tracking is best effort, so a busy or read-only profile can still serve a guide.

The task list holds up to 256 steps on the current tool instance. Switching workspace or access mode, or restarting the process, resets that in-memory list.

## Transfer a local skill

Choose **Import skill** in the skills view and select a `SKILL.md`, `.zip` or `.skill` file. Selecting `SKILL.md` includes the other supported files in its folder. Review the instructions and each reference before installing. The model may use installed descriptions in future conversations. A local copy can take precedence over a bundled skill. The preview flags this change. Archive an existing local copy before replacing it.

To export a saved skill, open it in the skills view and choose **Export**. Choose a new archive path outside the profile. The preview includes any bundled references, templates and license files that ship with the skill.

The CLI can also take a folder. The commands below preview an export and an import. Add `--apply` to the chosen command after reviewing the plan.

```sh
hermes-dotnet skills export hermes-agent ./hermes-agent.zip
hermes-dotnet skills import ./sample --category testing
```

In C#, `SkillCatalog.PreviewImport` and `PreviewExport` return an immutable plan with an overview, file list, sizes and complete text. Neither operation creates files. After the operator approves, pass the plan to `ApplyAsync`. It rechecks the source and destination and refuses stale previews and existing destinations. The importer prepares the files in a private folder before publishing the skill in one move. The exporter creates a new local ZIP file outside the active profile and bundled directory. No package is downloaded or run.

- Each archive contains one skill. Export preserves `[category/]name/SKILL.md` and relative references. Import also accepts a top-level `SKILL.md`. A named folder must match the YAML `name`. The current platform must be supported.
- Keep the frontmatter within 16,384 characters. The reader accepts a single YAML mapping with up to 32 levels of nesting and rejects aliases.
- Use UTF-8 files under `references/`, `templates/`, `assets/` and `scripts/`. Top-level `README.md`, `CHANGELOG.md` and license files are also supported. Scripts travel as plain text with no executable bits on Unix. Binary assets are unsupported.
- A package can contain up to 512 files and folders, with 256 KiB per file, 4 MiB of expanded text and a 5 MiB archive limit. Paths must be portable and unique regardless of case. Links, protected locations, hidden paths, encrypted entries and common credential patterns are rejected. The checks cannot detect every secret or unsafe instruction.
- The official Skill Hub can show reviewed examples that match a known public file by identifier, path and exact bytes. This exception is checked again on installation and applies only to the credential warning on that file. Local imports and exports remain subject to the original checks.

## Verify

From the repository root, run the focused tests with the .NET 11 SDK.

```sh
dotnet test tests/Hermes.Tools.Tests/Hermes.Tools.Tests.csproj -m:1
```

The tests use disposable workspaces and files. They run local shell commands and check denial, cancellation, timeout, redaction, read pagination, stale approvals, path restrictions, document extraction, image crops, patch rollback and profile isolation. Linux Docker and SSH tests use fixture executables to check arguments, access restrictions and cleanup. No Docker daemon, SSH server, working keys or provider account is required.

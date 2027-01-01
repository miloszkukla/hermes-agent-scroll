# Verification

The source target was [Hermes Agent on main at 3adeaf6](https://github.com/miloszkukla/hermes-agent-scroll/tree/3adeaf6889d7de273a430f43b72c1df0ed474d2e). See the [coverage guide](Port.md) for implemented features and exclusions.

## Release results

The clean Linux x64 build used .NET SDK 11.0.101, runtime 11.0.1 and Avalonia 12.1.6. Restore and compilation ran with warnings treated as errors. All **11,458 tests** passed in **29 test projects**, including both optional gateway checks. There were no skipped tests or build warnings. Counts come from the individual Release TRX reports. Each data-driven case counts as one test.

The first full run caught an old backup fixture using invalid run identifiers. The corrected fixture now uses the same GUID format as the client and also exercises an interrupted goal with a contract. The table includes the complete 153-case backup rerun. Both gateway scenarios also passed separately against a fresh upstream owner.

| Test area | Passed | Test area | Passed | Test area | Passed |
| --- | ---: | --- | ---: | --- | ---: |
| A2A | 54 | Gateway | 620 | Runtime | 649 |
| Application | 2712 | History | 94 | Server | 212 |
| Audio | 19 | Images | 82 | SessionServer | 174 |
| Backup | 153 | Learning | 119 | SkillHub | 65 |
| Board | 25 | LocalModels | 172 | Speech | 77 |
| Cli | 1624 | Mcp | 215 | Starmap | 31 |
| Code | 55 | Messaging | 481 | Storage | 732 |
| Codex | 291 | Migration | 124 | Tools | 1116 |
| Context | 150 | Portal | 124 | Web | 176 |
| Desktop | 814 | Routines | 298 |  |  |

## Reproduce from source

Use a .NET 11 SDK and a working NuGet package source. Run these commands from the directory with `Hermes.slnx`. The optional switch `-m:1` keeps MSBuild concurrency low.

```sh
dotnet restore Hermes.slnx -p:Configuration=Release -warnaserror -m:1
dotnet build Hermes.slnx -c Release --no-restore -warnaserror -m:1
dotnet test Hermes.slnx -c Release --no-build -m:1 --logger "trx;LogFileName=release.trx"
```

The regular test run uses isolated profiles, synthetic data and local transports. It skips two Python gateway checks unless configured below. Optional Python tool tests use `HERMES_TEST_PYTHON` or `/usr/bin/python3` on Linux. Symlink and IPv6 checks depend on the platform. Some tests start local processes or bind to random loopback ports.

To check the built CLI and desktop installation without a provider account, run the following command. Supply the executable of an extracted package to check that package instead. On Windows include the `.exe` suffix. This script uses the SDK and a short-lived .NET test server. It verifies streaming, restarts the CLI to continue the same session, checks the transcript export and discovers the matching desktop executable without opening a window.

```sh
dotnet run --file scripts/Smoke.cs -- src/Hermes.Cli/bin/Release/net11.0/hermes-dotnet
```

### Original gateway integration

These are optional developer checks. The native application itself does not need a Python installation. On Linux, supply a clean, trusted upstream checkout at the pinned revision and its prepared Python virtual environment with Hermes gateway dependencies. Do not point the check at a checkout containing credentials. The script starts a disposable process under your account. Its independent data directory and environment are for test isolation and do not provide an OS sandbox.

```sh
dotnet run --file scripts/CheckGateway.cs -- /path/to/clean/hermes /path/to/venv/bin/python
```

Add `--all` to run the full suite with the same fixture. The script generates a temporary profile and a second group member, serves a deterministic response over loopback, checks the owner PID and profile, runs the tests and cleans up its own child processes and temporary files. It writes `TestResults/gateway.trx` in each tested project, replacing any earlier report with that name. It does not install dependencies.

Alternatively, set `TEST_HERMES_EXECUTABLE` and `TEST_GROUP_EXECUTABLE` to separate isolated launchers before `dotnet test`. Each launcher must support `gateway attach --json` and return a one-use ticket. The group fixture needs two eligible local profiles. The test provider must answer “Gateway answered successfully.” The direct test creates and archives a chat. The group test creates and disbands a room. Never point them at your usual profile, an external service or a paid provider.

### Inspect the UI

Set `DESKTOP_TEST_ARTIFACTS` to an empty directory and run `dotnet test tests/Hermes.Desktop.Tests -c Release --no-build` to capture Avalonia headless Skia frames. The images in these guides use generated sample conversations and disposable profiles.

For interactive inspection on a trusted machine, build Debug and set `XAML_MCP=1` only for that process. Use a disposable `--home` and a synthetic provider. An attached debugger can inspect and change UI state. Release packages exclude XamlMcp.

```sh
XAML_MCP=1 dotnet run --project src/Hermes.Desktop -- --home /path/to/disposable/profile-root
```

## Additional checks performed

- **Linux desktop** — Ran actual Avalonia windows on an isolated X11 display with a loopback streaming provider. Used XamlMcp to test composing, file approval and undo. The file appeared only after approval and was removed by the approved undo. The inspected interactions reported no binding failures. A private D-Bus status notifier received the tray icon and five actions. The inbox opened from the menu and an active dialog took precedence over Quit.
- **Recovery** — Terminated a desktop process with a pending turn, reopened the same profile and verified the held prompt stayed unsent until an explicit resume. Separately terminated the native gateway process after a queued image received an acknowledgement. The restarted owner preserved the caption and bytes and delivered them once after resume.
- **Gateway** — Connected the Avalonia client to the original Python CLI and verified streamed replies, canonical history and group messages. Used local OpenSSH and an isolated SSH daemon with disposable keys for both native and original gateways. Unknown and changed host keys were rejected. Reconnect acquired a fresh grant, restored the session and left the owner running. Cancelling an IPv6 loopback upgrade closed its channel and both child processes.
- **Data and services** — Exercised Python-to-native SQLite migration and export with paired tool calls, local HTTP and WebSocket requests, peer tasks, signed webhook retries, and MCP over stdio and HTTP. Messaging and external provider tests use test servers, protocol fixtures or simulated responses.

### Main-branch parity checks

- **Conversation recovery** — Compared large, compacted and resumed sessions with the pinned Python owner. Exercised two WebSocket viewers, stale prompt selection, rewind with a lost reply and reconnect, and a native server killed on both sides of the SQLite commit. Only the selected cut committed. The other viewer converged on the owner's transcript.
- **Goals and loops** — Exercised goal and loop controls against the original owner. Killed a native CLI process during an active goal step and separately during evaluation. Reopening kept the charged attempt and required an explicit continuation. See [goals](Goals.md) and [the recovery drill](../scripts/CheckGoalRecovery.cs).
- **Local models** — On Linux x64, used an external CPU build of llama.cpp b12969 and a 115,744-byte deterministic synthetic GGUF model. In the actual X11 desktop, inspected the model, approved the engine, received two replies and stopped it. In a terminal, checked refusal, engine loss, owner death and multiple requests. Verified denied or stale endpoints received no credentials. These exercises establish process and protocol behavior. The fixture cannot measure model quality, large-model capacity, GPU support or performance.
- **Pause and resume** — While the desktop streamed a reply, engaged both root and profile holds from separate clients. Released one hold and verified the next draft stayed blocked under the other. Released the second, verified the draft remained in the composer and submitted it explicitly. The provider saw exactly two turns.
- **Subagents** — Steered one child, cancelled its sibling and checked the two outcomes sent to the parent in a Linux desktop, a private terminal and a terminal connected to the native WebSocket server. An independent C# viewer reached the original Python owner's children after the parent went idle. It confirmed the instruction reached the intended task and that stale handles could not affect its successor. Separate storage probes killed the worker owner and observed interruption without replay.
- **Side questions** — Used a synthetic provider and the original Python owner with both a new and an active conversation. The parent revision, admissions and message history stayed unchanged. A second authorized viewer on the original gateway received the question and reply. On the native owner, independent WebSocket clients verified requester-only delivery with no saved replay.

- **Queues and interruption** · During a streamed Linux desktop reply, two follow-ups were added, reordered and edited. Stopping held both messages. After review they ran once in the new order. Linux terminal tests also exercised steering and held drafts with private and native gateway owners. A C# client replaced an input at the tail, steered a live reply, stopped it and rejected duplicate interruption on the original Python owner.
- **Project plans** · The Linux terminal and desktop used a loopback provider that inspected a file. Requests advertised only `read_file` and `search_files`. Preview left the project unchanged. The approved Markdown under `.hermes/plans/` matched the reviewed bytes. Terminal paste and `--yes` did not bypass the save decision.
- **Project changes** · A Linux desktop with a real Git fixture separated staged and unstaged edits to the same file, included an untracked file in the working and combined comparisons, and made no inference calls for `/diff`. Managed reader tests cover packed objects, nested excludes, metadata changes, hostile helper configuration, unsupported stores and partial results.

- **Project instructions** · In a Linux desktop, no request went to the provider before the inspection approval. The approved run read one project file with a two-tool client and wrote an approved section while preserving the original CRLF bytes. Linux terminal checks changed the file during each approval and confirmed both stale decisions were refused.
- **Background work** · A Linux desktop ran `/bg` beside a held reply with one queued follow-up. The follow-up ran once, a new draft survived, and `/review` received saved conversation evidence. Two viewers observed an original owner’s completion. Only the requesting viewer received the answer from a native owner. An independent process-death check verified that one failed job left another process’s live job alone.

- **Conversation selection** — On Linux a desktop and a separate CLI shared a fresh profile. After a named chat, a reply, a named fork and a rename, another client inserted a chat while the picker was open. The displayed row still opened the expected ID. A separate rename during review invalidated the row and preserved the original conversation. One ordinary prompt reached the model fixture. The original Python gateway was also exercised for name creation and adoption, pagination, branching and resume.
- **Prompt editing** — The Linux desktop submitted a multiline draft beginning with `/pause` as literal text in a single request. Ctrl+E reopened the editor. An external edit between opening and applying the draft blocked replacement. Linux PTY tests exercised real GNU nano and Vim, cancellation, paste, typeahead and reviewed editor contents.
- **Transcript review** — A competing writer created the proposed HTML file while the preview was open. The desktop preserved that file. With a new destination the export produced a private `0600` file with the reviewed content and no executable HTML elements. Saving made no additional provider request.
- **Linked worktrees** — A Linux Git worktree with a relative pointer and separate common directory showed distinct staged, working and untracked paths. Only the selected checkout contributed changes. Replacing the pointer during consent blocked the preview. Neither operation called a model. Git fixtures included detached HEAD, packed refs and SHA-256 repositories.

- **Imported conversations** — Six real imports reproduced inline assistant thinking in Markdown, JSON and HTML export previews with and without optional redaction. The corrected previews omitted recognized private blocks. Literal examples, user text and stored originals remained intact. The checks include malformed and unfinished tags.
- **Deferred library decisions** — One .NET desktop and a separate CLI shared a fresh Linux profile. The CLI rejected a pending note while the desktop review was still open. The old desktop decision could not publish it. A second reviewed note was written with permissions `0600` and no extra model call. PTY checks included pasted approvals, Ctrl+C and `--yes`.
- **Private library durability** — A Linux child process retained a publication ticket through store disposal and source chat deletion. Killing it left the original bytes available for inspection as an interrupted change. Another client could not rerun it. Database snapshots excluded pending contents and decision authority.

- **Oversized peer requests** — Ten consecutive test runs checked chunked and fixed-length JSON at the 65,536-byte A2A boundary and one byte over it. A 66,000-character streaming upload also returned HTTP 413 in all ten runs. No oversized input reached a provider.

- **Client lifetimes** — The same Linux harness reproduced premature interruption on the older build with separate `XDG_RUNTIME_DIR` values. The corrected build passed five consecutive orderly-shutdown and crash pairs. A second process could stop work while two uncooperative providers retained their slots. Recovery after exit required no replay. [Reproduce the check](ClientLifetimes.md).

- **Desktop and terminal** — A Linux desktop started `/bg measure startup` against a held local fixture. A separate CLI with a different Linux runtime directory stopped the exact job. The desktop displayed Cancelled. The resulting row had no summary and no retained execution slot. Legacy CLI tests confirmed that status omits transcript data, redirected input cannot approve interruption and existing conversation text survives an approved interruption.

- **Blueprints and routine suggestions** — Compared the packaged catalog and schedule expansion against 4,526 deterministic Python cases including 613 invalid inputs. On a real Linux desktop, scheduling a weekday report for 17:30 and accepting a Daily briefing starter for 08:00 created exactly two jobs with no runs or provider traffic. The CLI and desktop distinguish seven supported templates from the nine that require unavailable services. Daily briefing has a no-data greeting and does not fetch calendar or inbox data.

- **Acceptance and recovery** — Two scheduler processes accepting the same proposal observed the same job ID. Stopping a process before commit preserved the pending proposal. Stopping it after commit left exactly one job. Tests exercise stale reviews, five pending items, bounded receipts and explicit acceptance. A local provider fixture exercised the separate request, storage and scheduling decisions for `/suggestions from-chat`.

- **Messaging** — Adapter tests exercised sender and thread isolation, masked identity, mute and unmute, expiry, retry deduplication, footer settings and quiet startup. These runs used local fixtures without live messaging credentials.

- **Skill bundles** — The catalog matched 108 comparisons against the pinned Python helpers. In a Linux desktop profile, creating `/check-release` with two guides made no provider request. Replacing a guide during confirmation invalidated consent and kept the draft. A fresh confirmation produced a single request with both guides in order, the amended text and one recorded use per guide. Tests also cover composer autosave during review, command collisions, admission and backup with malformed definitions, links and credential-bearing content.

- **Terminal and backup** — Private, managed GGUF, gateway and shell pseudo-terminal runs checked bundle routing and reviewed YAML changes, including edits from another process. A desktop backup and restore kept member order and displayed the definition count. A change to a backup preview invalidates the earlier approval.

- **Skill curator** — In the real Linux desktop, the curator distinguished 43 packaged guides from one eligible profile guide. The move review showed both locations and all package files. Archive and restore retained the original category and reference document without any provider calls. Hard-linked package inputs blocked the scan until replaced by ordinary files.

- **Curator recovery** — 79 focused tool cases cover age boundaries, pins, bundles, metadata and partial moves. Desktop tests exercised the whole package, denial and changes during review. Five Linux terminal scenarios covered shell, private chat, gateway, GGUF and replay of an edited message. Neither replay nor pasting an approval into the native editor bypassed a decision.

- **Private history retention** — Real desktop launches on Linux under Xvfb and terminal sessions under a pseudo-terminal each removed exactly one eligible archive and kept six protected records in disposable profiles. The fixtures checked all stored messages and the saved draft, a second launch within 24 hours, explicit targets, redirected input, `--yes` and commands that cannot start cleanup. Opening a specific archive instead kept all seven records, including the previous selection, through later launches of both clients. Separate clock tests checked the last tick before 90 days and the boundary itself.
- **Compatibility and ownership** — Linux processes using earlier database revisions and the new revision exercised editor exclusion, process death, competing initialization and header downgrades. Old databases remained usable without automatic deletion. Backup and restore tests excluded consent and origin proof. The destructive checks used only synthetic profiles.

- **Mixture of Agents** — A Linux Xvfb desktop used a loopback streaming provider with distinct advisor, aggregator and ordinary model IDs. An existing chat began with a private exchange. Each advisor saw only the new question, without tools. Declining aggregation kept the draft and recorded two requests. Repeating with both approvals sent the exact question and the two ordered replies to the aggregator. A follow-up went to the ordinary model. The SQLite transcript had the system instructions and three user/assistant pairs. The terminal usage report counted all seven calls, including both declined-stage advisors, with 133 input and 77 output tokens.
- **Approval and accounting** — Disposable terminal sessions and headless desktop tests covered two and three advisors, changes during review, held questions, stop, literal commands, credentials, retry and earlier drafts. Synthetic streams for all three transports exercised partial usage on failure. SQLite and backup tests covered duplicate settlements, cancellation, late accounting, interrupted runs and omission of destination details on transfer. No live model account was charged.

- **Git worktrees.** A Linux terminal checked an entire 120-file manifest, rejected pretyped and pasted consent, and caught a pause after review. In Avalonia on X11 a second disposable Git repository contained an uncommitted edit. After approval, an independent Git process verified the new locked detached checkout, clean status, exact HEAD and committed file bytes. The original workspace, branch and edit remained intact, and no provider request was made.

- **Lost-turn recovery.** The pinned Python gateway settled two same-execution admissions, including cases with a replacement owner and a captured answer. Waiting work ran once. A Linux native gateway exercise used four processes and two forced exits, one after committing the transcript evidence. The owner blocked HTTP and queue bypass attempts, kept the original receipts and held the waiting image. Only the explicit release dispatched that image, without the interrupted inputs. Mixed receipts and stale mounts kept the desktop in receipt review.
- **Large tool results.** Generated expressions retained the masking patterns and 500 ms scan limit. Twenty half-megabyte synthetic responses kept their ordinary text and masked trailing credentials. On Linux, 40,000 comparisons of the generated and earlier matchers across plain text and code produced identical results on randomized fixtures.

- **Client navigation and diagnostics** — Exercised command filtering, draft recovery, Unicode, narrow resizing, direct and queued commands and connected diagnostics. Seven Linux terminal exercises covered private, connected and local GGUF modes including Ctrl+P during active queue handling. The Avalonia report was checked for the absence of user text and paths.

- **Client display** — Tested timestamp toggles in both open panes, across profiles and on a connected session. Linux terminals exercised the static busy mark, prompt width, queue and prompt states, old command shortcuts and battery fixtures. Windows battery support was compiled only. macOS reports the reading as unavailable.
- **Live replies** — Ran two real Avalonia processes with one disposable profile on separate Linux displays. A one-use invitation connected the viewer to a paused local fixture. Disconnecting left the owner streaming. The final history contained one answer per prompt with no invitation in messages or drafts. Separate two-terminal checks included abrupt exit, replacement database, duplicate viewers and invalid invitations.
- **Private handoff** — Used authenticated synthetic Telegram envelopes, a fake HTTP handler and a real local journal. Verified same-second rejection, thread isolation, permission changes, concurrent acceptance and revocation after disclosure admission. Three forced exits covered disclosure before sending, recipient creation before publication and route publication before source commit. Each recovery required a fresh command, with one recipient chat, one note and no automatic resend. A subsequent explicit question included the note and no operator history or tools. A real Linux PTY refused pretyped confirmation even with `--yes`, showed the recipient and exact text, kept the note out of status, then cancelled the offer and revoked the destination without changing saved messages or drafts. No live messaging account was used.

- **Reviewed speed selection and usage** — Used simulated direct OpenAI, Anthropic and xAI requests, measured service-tier receipts and a controllable clock. Checked per-turn timing across tools, steering, cancellation and pending messages. Exercised cost confirmation in a private terminal and in Avalonia, stale provider and key rejection, a cost summary with unpriced rows and a queued prompt that must return to the ordinary route. No billable endpoint was contacted.

- **Local clipboard** — With real xclip in two disposable X11 displays, compared copied Unicode and Markdown against saved replies, including a 317-byte answer from an Avalonia window. Checked a numbered answer, failure skipping, a malformed PNG, image staging and removal in a private terminal. Saved a desktop draft containing just the pasted PNG and confirmed one user turn, one assistant reply and one synthetic provider call. Also checked blocked remote, queued and pasted controls. Native Windows and macOS clipboard support and Wayland helpers remain untested on their respective systems.

- **Lock release during process starts** — Reproduced a transient Unix file lock that could survive a deliberate close while another process started. Simulated inheritance using duplicated descriptors and checked a separate owner still blocks acquisition. The corrected Linux application passed both inherited descriptor checks and all 120 policy changes while launching 400 short-lived children.

- **Telegram delivery order** — Split an ambiguous fixture into two synthetic polls so a new-chat command follows the status reply. Separate tests interrupt a generation during startup and verify a replayed reset cannot interrupt its replacement.

- **Messaging connections** — Exercised a separate local host from a real Linux terminal. Checked JSON status, fresh approval, refusal of piped consent, a declined pause, an accepted pause, resume with email unaffected and offline status after shutdown. Tested a replaced owner, a stale review, independent failures and abrupt process termination with synthetic adapters. The desktop checks cover live controls and invalidation on a new run.

- **Installed plugins and billing** — Inspected a disposable home through the executable. Even enabled Python plugins stayed inert and no default profile was created. Used fake Portal responses to check one request per read, cancellation, expired or changed authority, disallowed redirects, safe errors and the two account views. No real account data or payment actions were involved.

- **Images and terminal palettes** — Ran terminal checks for link rejection, quoting, bracketed paste, queues, detach, palette persistence and color suppression. In Avalonia, previewed a staged image with a saved caption. Verified that invalid images, restored controls, stale authority and connected sessions cannot open a new local file.

- **Public reader** — Attached a private Linux desktop to a synthetic provider, interrupted an active reply by disconnecting and checked the transcript and unsent draft after closing. A real terminal discarded pretyped approval. Declining a destination left one refusal in the transcript. With network tracing enabled, revoked the reader at the approval prompt for both `web_search` and `web_extract`. Only the local model connection was opened. Simulated HTTPS fixtures cover navigation, redirects, result review, back, scrolling and expiry. No signed-in browser or live website was used.
- **Model library** — Compared seven pinned builds with synthetic and detected CPU budgets. Staged a synthetic GGUF on the Linux desktop and checked its bytes and owner-only permissions. Separately approved llama.cpp, received the expected `OK`, stopped the process and checked the saved chat and empty configured-provider log. In three pairs of attended terminal imports to the same destination, exactly one call published the file. Verified its digest, directory mode 0700, file mode 0600 and absence of temporary copies. Cancelled a 128 MiB transfer and killed another during copying. The cancelled copy was cleaned up. The crash left a hidden partial file, which a new process excluded from the library.

- **Conversation model and reasoning** — Drove private and named chats in real Linux terminals, including streaming, non-streaming, plain text, color disabled and a connected gateway. Local fixtures captured the requested model and effort. Exercised route edits, cancelled reviews, service tiers, two chats, single-conversation reset and sending with no profile changes. A paused draft and a declined project-file reference blocked a model change until the original prompt was resolved.
- **Input during replies** — Sent keyboard input in all three modes to synthetic streaming providers in the terminal and Avalonia. Checked an answer ending before Enter, typeahead during clarification, pasted commands, shutdown, an already held queue and an interrupt as another queued turn began. A retained input required a separate send decision even with `--yes` in a terminal. Desktop checks combined each mode with a reader, a reasoning choice and a reviewed speed tier.
- **Tool groups and progress** — Verified frozen settings during active work, future group selection, stale approval refusal after a competing profile edit, an unchanged queue, inert MCP inspection and focus behavior in split views. In a Linux terminal with a configured executable fixture, pretyped consent was discarded and the fixture never ran. Switching display levels kept the persisted messages, usage and approval outcomes.
- **Session reports** — Checked session-specific accounting against profile totals, unknown usage, partial prices, service tiers, model changes, drafts, shared chats, a local GGUF session and a compacted transcript. The read-only reports made no provider request.

### Returning to a private chat

- **Earlier files** — Two attended terminal sessions and follow-up CLI processes used one disposable Linux project and profile. A loopback model patched a file. After a declined review, explicit retention preserved an earlier UTF-8 BOM and CRLF version. With the fixture stopped, checks covered archive and restore, guarded deletion, transcript export, hand edits, a destination created during review, a successful copy to a different file and removal. Recovery made no provider request. Separate Avalonia windows compared, copied and forgot a retained version without changing the saved transcript. Storage and backup tests covered changed ownership, profile replacement, locks, quota, concurrent removal and omitted records.
- **Reading and tab recovery** — Private tests covered competing archives, closed tabs and stale or replaced owners. A separate process committed a private answer and a second process read or acknowledged it. The desktop exercised foreground, dialog, scrolled, minimized, split and stale bulk-review states. Reading settings were checked with both panes visible, at the smallest supported window and with an approval open at the largest text size.
- **Reusing input** — A Linux X11 window revisited a question, edited it over an unrelated saved draft, switched chats, closed and reopened the original tab and sent the edited text. After closing, SQLite contained the original unsent draft and the two expected user messages. A later temporary edit triggered a discard review. Headless checks also covered renewed session state, changed drafts, snapshots, staged files, slash commands, navigation and undo history.
- **Model favorites** — Filtered an offline list and starred and removed exact model IDs. An explicit catalog load used a loopback fixture. The test switched routes, replaced a profile, exercised pointer and keyboard shortcuts and canceled the charge review without changing the active model.

- **Reader cancellation timing** — Forced page revocation to complete before the outer cancellation callback at both the navigation and publication prompts. The active turn reported cancellation and neither path shared a captured page. All 35 browser-connection cases passed four times in the focused check.

### Working in more than one chat

- **Quoting an earlier reply** — In the running Linux desktop, selected three words with the keyboard and clicked the action with the mouse. Inspected the next two requests to a loopback streaming provider. The first quoted only the selection. The second had no reply note. The database held the original user text. A separate regression exercises a pointer click and a focus change followed by Enter.
- **Pending questions** — One background tab requested a file write while a new chat had an unsent draft. Closed the waiting tab, continued typing and reopened the request from **Needs input**. Denying the write left the file absent. The provider received the denial and no part of the unrelated draft. Automated checks also cover connection loss and stale request IDs.
- **Chat markings** — Checked reactions on identical text in different panes, a competing update, message removal and restart. Checked project color inheritance, competing selections, clearing and restoration. Compared ordinary prompts and backups to make sure they omit these local annotations.
- **Finding a model** — Filtered a 1,201-entry test catalog. Checked an offline manual ID, hidden and starred entries, restored visibility, modified routes, stale settings and narrow windows. Selecting an ID still required a separate model review.
- **Command reference** — Compared the pinned registry with private, connected and local-model help. Six attended terminal lookups on a disposable profile exercised topics, aliases and migration hints. Checked filter changes, active chats, shortcut collisions and draft preservation in Avalonia.

### Offline GGUF assembly and integrity

- **Reference comparison** — Used the [assembly check](CheckModelAssembly.md) with the pinned Linux CPU tools from llama.cpp b12969. The script generated a 115,744-byte model. Four ordinary parts and five parts with a metadata-only first file produced the same standalone bytes. The independent reader compared all 23 retained metadata entries, 12 tensor descriptors and their payloads. Both fresh launches returned `OK`, stopped, then refused a one-byte tensor change before showing launch approval.
- **Running desktop** — Assembled the five-part set in a Linux desktop window, checked mode 0600 and compared the whole result to the original. A one-byte change failed both **Verify copy** and **Review launch**. Restoring it enabled a separate review. The live CPU server answered `Hello` with `OK`. The ordinary provider received no traffic. The server process exited with the app.
- **Terminal and storage** — Used an attended PTY with disposable profiles. Redirected streams, stale input, pasted challenges, `--yes` and changed sources did not approve assembly. Ctrl+C returned 130. A same-name file in the working directory could not redirect verification. Tests also cover overlapping publishers, stale file and folder identities, malformed parts, shutdown during review and the 32-part limit. Windows and macOS ownership code was compiled only.

- **Retention review at startup** — Reproduced a non-exclusive SQLite preview race in disposable profiles. Repeated the desktop interaction 320 times after the correction. Checked that refusal still applies to a changed principal file, rollback journal, stale decision and cancellation. The exclusive save and maintenance checks remain separate.

### Private Codex sessions

- Ran [the compatibility check](Codex.md#check-compatibility-offline) on a fresh isolated Linux profile using Codex CLI 0.180.0. With networking unavailable, the installed app-server completed initialization, returned signed-out status and opened a new ephemeral thread with no exposed tools or environments.
- In a separate network namespace with only loopback, a synthetic provider received two turns from the installed executable. The second request included the first exchange. Neither request offered tools. The desktop and terminal sign-in, approval, dismissal and cancellation exercises used a fixture executable. No live account, login or provider was tested.
- In a real Linux desktop session on a virtual display, checked two replies, ending the chat, cancelling a second launch and keeping the previous private draft. In an interactive terminal, checked redirection, resize, stale input, device display and cancellation, ambiguous shutdown and explicit sign-out.
- Started a second terminal in a different runtime directory against the same temporary profile. Each account or chat action was refused before approval while the first chat held the profile. Killed the first owner during a pending send and verified its sandbox descendants were gone before another grant. The journal and daily ledger retained one request with unknown usage, with no automatic retry.
- Tested separate accounting for interrupted requests, confirmed token counts, stale receipt rejection, JSON transfers and backup restoration in [the storage](../tests/Hermes.Storage.Tests/CodexReceiptTests.cs) and [backup](../tests/Hermes.Backup.Tests/BackupCodexUsageTests.cs) suites. See [Codex chat](Codex.md) for limitations.

### Public GGUF model library

- Used the production anonymous metadata client to search for `inkling` and parse 20 results. Looked up `unsloth/Inkling-2-Mini-GGUF` and `bartowski/Llama-3.2-1B-Instruct-GGUF`. At the time of this check, 10 and 18 builds respectively passed the local filters. A separate test used HEAD requests for one pinned file from each listing. Both redirect identities and final response headers passed the production checks. No public model weights or credentials were used. This does not verify a live file transfer.
- Exercised search, inspection, a mismatched digest, cancellation and split assembly on a real Linux virtual display. The test build replaced HTTP delivery with a synthetic handler. The app returned to **Profile copies** without launching an engine. The mode-0600 result matched the original 115,744-byte fixture byte for byte.
- Repeated the synthetic terminal flow with redirected streams, a pasted response, a resize, a rejected save and a cancelled transfer. Verified both standalone and four-part copies with `local verify`. Rechecked the reviewed source list and separate assembly approval across terminal pages.
- The [offline suite](ModelHubNetwork.md#offline-verification) also covers changed credential rules between requests, input spelling, duplicate paths, release membership, byte limits, occupied filenames and profile replacement. Check [split storage limits](ModelHubAssembly.md) before trying other platforms.

### Per-server MCP choices

A rebuilt .NET terminal on a real pseudo-terminal and the Avalonia app under X11 each used a disposable stdio server. Opening the list was offline. One inspected connection recorded initialization and two pages of `tools/list`, then closed. Neither client invoked a tool. Selecting one of two eligible names kept the original filters and a disabled second server. The saved file had Unix mode `0600`.

- **Terminal** · Replacing `mcp.json` by identical bytes during connection approval blocked startup. Cancelling preserved the exact bytes. A new review persisted an empty selection and toggled a server without connecting. Eight isolated input tests with a disabled dummy server checked typeahead, foreground loss, resizing and bracketed paste across the handover to chat. A repeat of the [Model Hub](ModelHub.md) terminal exercise with synthetic HTTP responses checked the shared review screen.
- **Application** · [Loopback MCP tests](McpPickerVerification.md) exercised non-reusable selections, independent live catalogs and reserved utility names. A side question, pending job approval, active work in another client or work starting during review prevented a policy update. Windows replacement and macOS exchange require native validation. No real configured server or external account was used.

### Reviewed completion contracts

- The Linux desktop against a loopback provider created a private conversation, requested a [draft](GoalDrafter.md), saved all five fields paused, and later ran one separately approved turn. The three requests arrived in order. Drafting and evaluation each received two messages and no tools. The work request exposed 31 tools. The database retained the five fields, one turn and exactly three requests in the usage totals, with 546 input tokens and 111 output tokens reported by the fixture.
- A real Linux pseudo-terminal covered rejection before the send, rejection after a paid-request simulation, saving without starting, inspecting the contract and rejecting a run. A subsequent approved turn supplied two distinct passages to the [completion check](GoalContractJudge.md). Four requests in the full exercise accounted for 728 input tokens and 148 output tokens. The fixtures used no live provider account.
- Storage checks cover legacy criteria, interrupted writes, stale revisions and preserving terms across restarts. A killed process left a pending [usage record](GoalDraftUsage.md). Recovery and backup checks confirmed the request did not replay. Client checks also cover indirect input, pasted controls and Unicode line separators in field labels.

- After extracting the Linux package, we repeated the draft, save and run workflow in both clients. The desktop rejected a nested side question before and after creating a chat. The saved conversation contained no such question. The terminal recovered interrupted runs during tool execution and evaluation, each with a single charged turn and a new review before resuming.

- In a Linux pseudo-terminal the packaged MCP client listed both pages from a disposable peer without invoking a tool. Replacing the configuration file during approval prevented a launch. The packaged model library rejected redirected input for search, repository inspection and download. Declining all three in the foreground left the profile without a model file.

## Package checks and limits

| Build | Checks |
| --- | --- |
| Linux x64 | Extracted both self-contained applications, exercised the CLI against an isolated streaming fixture and launched the native Avalonia desktop on X11. |
| Windows x64 | Cross-published a ZIP and checked PE x64 launchers, runtime metadata, native libraries and documentation. No Windows execution. |
| macOS arm64 | Cross-published a tar archive and checked the Mach-O arm64 executables, executable permissions, application bundle, property list, icon, runtime and native libraries. No macOS execution. |

The binary archives contain both clients, guides and license notices. They have no developer signing certificate, installer, updater or macOS notarization. Release output was checked for debug symbols and XamlMcp. Use the SHA-256 manifest supplied with the archives to check their integrity.

No live provider accounts, production gateways or real message recipients were used. Physical audio hardware, cloud credentials, external service policies and platform signing were not validated. Integration checks verify the specific workflows described here. They do not establish full compatibility with every upstream command, extension, adapter or hosted service.

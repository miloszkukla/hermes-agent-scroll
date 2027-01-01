# Conversation context

Hermes keeps the original transcript in the profile database and builds a shorter view for the model when needed. Compaction changes the active history used for future requests. It keeps the original rows available in the transcript. A summary is an aid to continuity, so check the original exchange before relying on an exact quote.

## Start a conversation

The first turn saves the opening instructions and the conversation start date. You can put a personal identity in `SOUL.md` beside the profile's `settings.json`. An empty or missing file selects the bundled Hermes identity. Hermes skips the obsolete Bot Mode section titled `## Messaging other agents` when reading an identity. The file stays unchanged.

The prompt combines that identity with profile instructions, project rules, the workspace path, an index of available skills and guidance for the tools offered on the turn. The skill index reserves space for names before shortening descriptions. Local guides come first, and category headings appear when space permits. If the names alone exceed 6,000 characters, the index reports how many guides were omitted. Use `skills_list` to see the rest. Listing a guide does not load or run it.

Project files are optional and are skipped in chat-only mode. When enabled, the lookup begins in the selected workspace and follows its Git worktree up to the repository root. Outside a Git worktree only the selected directory is considered.

1. The nearest `.hermes.md` or `HERMES.md` wins. A leading YAML header is omitted.
2. Otherwise Hermes reads one agent file per directory, from repository root to workspace. At each level it tries `AGENTS.override.md`, `AGENTS.md`, then `agents.md`. Identical content is included once.
3. If there are no agent files, Hermes tries `CLAUDE.md` or `claude.md` in the workspace.
4. The last fallback is `.cursorrules` followed by `.cursor/rules/*.mdc` in filename order.

The reader skips symbolic link files and limits the combined project text. For long files, Hermes keeps both ends and identifies up to 15 omitted Markdown headings outside fenced code blocks. It flags some hidden or suspicious instructions and masks recognized credentials. These checks are heuristic. Review instructions from unfamiliar repositories and disable project files when a workspace should stay out of the prompt.

## What changes in an open chat

For a new local conversation opened in **Ask** or **Read only** mode with Memory enabled, Hermes adds the current profile notes to each eligible model request. This includes approved [learning suggestions](Learning.md). Replacing or removing a note changes the next request, including after a restart. Disabling Memory or using chat-only mode suppresses the live block. The conversation's system row and user messages never store this block. Anything you or the model explicitly wrote in a message, or that a tool returned, can still appear in the transcript.

The profile database records which original conversations are eligible when the first two messages are saved. A pasted system prompt cannot grant access. Branches, imported histories, portable restores, older chats without that record, unattended turns and workspace-only API chats receive no automatic note updates. Older transcripts can still contain previously saved instructions or notes. Start a new local conversation to use the current profile in those cases.

A [portable backup](Backup.md) preserves saved notes separately from chat history. Review and confirm the provider before resuming a restored conversation. That choice allows the selected provider to receive the history and leaves automatic note updates off for that conversation.

The normal limits are 2,200 characters for `memories/MEMORY.md` and 1,375 for `memories/USER.md`. A manually edited file can still contribute up to twice its usual allowance with a warning. A turn skips a note file if it is unreadable, linked, invalid UTF-8, larger than 32 KiB or contains more than twice the normal allowance of usable text. The other file is checked independently. Warnings omit the file path and note contents. This safeguard never rewrites the files.

Identity, profile instructions and the skill index normally stay fixed between turns. After a successful compaction, the next eligible interactive turn refreshes the instructions once and retains the original start date. Project files and skills are reloaded only when allowed both at the opening turn and at refresh time. A preview never triggers that refresh. Start a new conversation if you need changed instructions immediately.

## Fit a request into the model window

![Context window with the token estimate, reserved output and current tool groups](images/context-window.png)

Choose a context window and output allowance that match the provider. The input budget is the context window minus the output allowance. The estimate includes system messages, conversation text, reasoning fields, tool definitions, tool calls and attachments. It approximates most text at four UTF-8 bytes per token, uses roughly one token per CJK character and allows 1,500 tokens per image. A provider's tokenizer and vision pricing can differ.

With a 64,000-token window and 4,096 tokens reserved for the reply, Hermes has about 59,904 input tokens. It starts reducing a request at roughly 50,918 tokens with those settings. Larger model windows use different thresholds.

- Hermes first removes repeated tool output and shortens older results. It can replace stale screenshots with text markers. Unread image results from the current tool batch are kept together.
- If the request still needs space, Hermes summarizes a middle range. It keeps the system prefix, the active user request and complete tool-call groups. It normally protects the opening messages and a recent tail. During overflow, it can release older protected rows to make room.
- The selected HTTP provider may receive an extra request to produce a summary. The summary input contains excerpts, tool names and arguments, attachment names and references. Hermes excludes the protected system prefix, binary attachment data, private reasoning and the arguments and results of native `memory`, `skill_view` and `skill_manage` calls. Recognized credentials and the configured model key are masked. The provider may charge for this additional request.
- When space permits, the handoff preserves selected user excerpts, diagnostic codes, paths and issue references. It can carry up to eight guide names from successful reads of `SKILL.md`. These names help locate the latest instructions. A failed read or a request for a supporting file adds no such reminder.
- Automatic standing-goal prompts remain visible in the original transcript. When summarizing those rows, Hermes substitutes a short marker and excludes the prompt from quoted user requests.
- Quoted user requests exclude the attached payload from [local workspace references](WorkspaceReferences.md). The general summary can still incorporate the attached content.
- A failed summary route can fall back to a deterministic excerpt. A rejected or incomplete summary leaves the existing context intact. Cancelling a turn prevents publication of a pending summary.
- If the remaining task is too large, Hermes reports the approximate input size. Shorten the request, use fewer tools or choose a model with a larger context window.

To request compaction explicitly in the CLI, enter `/compact` or `/compress`. You may add a focus, for example `/compact Keep the schema changes and pending migration tests`. A short transcript can stay unchanged if a summary would take as much space as the messages it replaces.

## Inspect context

Use `/context` during a CLI conversation or `hermes-dotnet context SESSION_ID --json` for a stored chat. The desktop uses the same local estimate. Inspecting context counts eligible live notes, leaves the transcript unchanged and makes no provider request. A new chat gets a provisional prompt without creating a session or opening project instructions. A pending refresh also makes the estimate provisional until the next eligible turn.

- **Used** includes the replayable history and the enabled tools for this surface. It excludes unsent drafts, future tool results and the output reserve. An oversized history can exceed 100% of the configured window.
- **Headroom** is the remaining input space after reserving the reply. It stops at zero. The **threshold** marks when the next request may need compaction. Crossing it does not change the stored chat during inspection.
- **Active messages** count the stored rows used for replay, including hidden prefixes and summaries. **Visible messages** count the original transcript. **Compacted messages** are the originals replaced in active history. The summary count describes currently active summaries. Combining two old summaries into one reduces this count.

Enter `/context all` for details about message types, tool groups and indexed skills. These figures subdivide the totals. A tool call includes the arguments, while tool results include the returned text. Image costs appear under attachments. Replaying a missing tool result can add a temporary error message to the estimate. Hermes identifies parts of a stored system prompt by section headings, so custom instructions can shift the distribution among categories.

Reports contain counts and fixed labels. Indexed skills use ordinal numbers to keep their names and descriptions private. Session paths, credentials, prompt text, reasoning and tool arguments stay out of the report. An inspection never starts MCP discovery, so tools from external servers are omitted. Workspace-only gateway reports limit tools to the allowed file operations and clarification, and omit personal instructions from provisional prompts.

## Keep recent exchanges

Enter `/compress here` to preserve the two latest user exchanges, or `/compress here 4` to preserve four. The boundary starts at a user message and protects everything after it, including tool calls, results and images. Hermes summarizes only the preceding conversation and keeps the system prefix. If the protected portion leaves too little room for a useful summary, the history stays unchanged.

`up to here N`, `--keep N`, `--keep=N` and `-k N` select the same boundary. Counts must be between 1 and 100. Choose a focus or a boundary in a single command. Invalid options, out-of-range counts and `--aggressive` are rejected before contacting a provider.

Use `/compress --preview here 4` to estimate the change locally. `--dry-run` and `--dryrun` are aliases. A preview uses a local excerpt and leaves the stored transcript unchanged. The final model summary may differ in size.

## Resume an interrupted turn

Before replay, Hermes matches tool calls to recorded results and restores their order. A missing result becomes a temporary error indicating an unknown outcome. The tool is never executed by the replay step. Check whether an external action completed before retrying it. Synthetic or reordered rows prevent an automatic summary from replacing an ambiguous range.

For offline verification, run `dotnet test tests/Hermes.Context.Tests/Hermes.Context.Tests.csproj`. The native implementation draws on the [Hermes compaction policy and tests](https://github.com/miloszkukla/hermes-agent-scroll/tree/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/compaction). It uses the configured model and local estimates. Provider-specific compaction APIs and the complete upstream redaction registry are outside this implementation.

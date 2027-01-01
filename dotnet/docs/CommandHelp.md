# Command help

Use `/help` or `/?` in an idle chat. Add a name or phrase to look up commands, aliases, arguments and descriptions. Search ignores case. Enter up to 128 characters on one line. The results are reference text. Looking up `/rollback`, for example, never proposes or performs a file change.

| Try | What to look for |
| --- | --- |
| `/help /q` | Queue actions and the difference between private and connected queues |
| `/? --keep` | Context compression options |
| `/help Workspace` | File history, retained copies, Git changes and worktrees in a private chat |
| `/help skills` | Local skill shortcuts where available |
| `/help /skills` | The command to inspect skills and pending changes |
| `/help snapshot` | A migration hint for a retired command |
| `/help 2` | Page two in a connected terminal |

## Desktop

Open **Browse slash commands** from the command center with Ctrl+K to keep editing an unsent message. The separate **Keyboard shortcuts** entry opens the same reference with a filter. Type to filter the results immediately or choose **All**, **Keyboard** or **Skills**. No result has a run action. The sheet has only a Close action and Escape also closes it. Neither selecting text nor Ctrl+Enter in the search field submits a message.

![Search commands and keyboard shortcuts without running them](images/command-guide.png)

The private guide opens on built-in commands and shortcuts. A regular search also checks permitted skill and bundle descriptions. The Skills filter lists only skills. Refine searches that exceed 120 results. The command center itself can run actions, so open the reference before browsing unfamiliar commands.

Use a direct help command at idle. Active, history-only and provider-review tabs offer a keyboard reference through the command center. Browsing does not navigate away from the chat or replace its draft. When you type a command into the composer, Hermes consumes the command and restores a separate saved draft if one exists. Attached files stay in place. Queue and steering controls reject nested help commands.

## Terminal

The idle prompt groups results by topic. The private overview keeps individual skill names out of the default output. `/help skill` and `/help skills` show only available private shortcuts. Terminal `/palette` and Ctrl+P are separate pickers for staging a command.

A connected terminal accepts positive numeric page numbers, with 12 commands per page. This is a local reference for the client. The search makes no owner request. A connected owner can support fewer actions. For example, use the desktop activity panel to review connected automation changes. A private terminal also supports a separate queue hold. A local text model has a smaller set of commands and uses `/q TEXT` only at idle.

Type help directly. Input deliberately submitted as literal message text, including through an external editor or a literal queue action, can still be sent as text. Help does not change those controls.

## Scope and compatibility

Private shortcut lookup uses enabled library metadata. Descriptions are bounded and checked for credentials. Help does not run guides, load plugin code, start MCP servers, contact a provider or record skill use. Connected and local-model help omit private shortcuts. A group chat has a smaller reference. Use the actual command in an appropriate chat to review any required permissions.

The [pinned registry](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py) contains 91 command names, 16 aliases and 27 retired spellings. [Regression coverage](../tests/Hermes.Application.Tests/CommandHelpRegistryTests.cs) tracks these names independently of native dispatch. See [command parity](CommandParity.md) for workflow differences.

Retired commands display a local hint when possible. A hint never runs its replacement or repeats the supplied arguments. For example, `/commands` points to help, `/switch` suggests `/resume`, and `/upgrade` explains that the native billing report is read-only. Pet creation and unbounded heartbeat scheduling remain unavailable in private chats. Private file checkpoints and portable profile backups serve different purposes.

Several upstream retirements remain valid native actions. In private chat these include `/export`, `/set-home`, `/reload-mcp`, `/reload-skills` and `/subgoal`. The private terminal also keeps `/sessions`. Connected controls include `/heartbeat` and `/subgoal`. Native actions keep their normal permissions and validation. A skill with a retired shortcut name cannot replace that command.

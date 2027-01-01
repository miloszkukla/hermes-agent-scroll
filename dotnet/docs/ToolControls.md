# Tool controls in private chats

Use these commands at the idle prompt in a local [terminal chat](CLI.md) or the private Avalonia composer. They don't start a model request. The desktop preserves the saved caption and existing attachments. Tool groups belong to the selected **profile**, so a saved change can affect several conversations and future automated runs.

| Command | What it shows or changes |
| --- | --- |
| `/tools` | Local tool names and descriptions for this workspace, access mode and client. Web, A2A and MCP schemas depend on configuration at turn time. |
| `/tools list` or `/toolsets` | The enabled and disabled groups. Try `/tools list terminal, files` for selected groups. |
| `/tools disable terminal web` | Review a profile change that removes those groups from future turns. |
| `/tools enable files` | Review a profile change that permits file tools where the chat already allows them. |
| `/mcp`, `/mcp list` or `/mcp status` | Check local MCP configuration and see aggregate counts without starting discovery. |
| [`/mcp manage`](McpPicker.md) | Open an offline server list. Approve a connection to inspect names or review and save a server switch. |
| `/reload` | Check saved settings, the skill index and MCP configuration again. |
| `/reload skills` or `/reload-skills` | Count local and bundled guides again. |
| `/reload mcp` or `/reload-mcp` | Revalidate local MCP configuration. |

![Local list of available tool groups and permissions](images/tool-groups.png)

## Review a permission change

Group names are case-insensitive. Separate several with spaces or commas. Use `files`, `terminal`, `skills`, `memory`, `history`, `planning`, `routines`, `board`, `delegation`, `web`, `mcp`, `clarify`, `images`, `a2a` or `desktop`. Choose each group by name. Individual tool names such as `read_file`, MCP server names, numbers, duplicate names and blanket `all` or `none` switches are refused.

1. Run `/toolsets` and check the profile and access mode.
2. Enter the change directly, for example `/tools disable terminal`.
3. Check each group, its capabilities and the old and new states. Confirm the profile save in the terminal or choose **Save for profile** in Avalonia. Declining leaves the previous settings in place.
4. Use `/tools list terminal` to check the result.

Both the saved profile and this client must have Ask access. A read-only or chat-only launch, a temporary group override, a paused host, active automated work or a pinned local API can prevent a change. The terminal refuses `--yes` for these changes. Connected, standalone local-model and unattended sessions cannot apply the commands. A paste into the terminal, a restored control, a queued command, retry or steering message cannot authorize a change.

Hermes rechecks the live profile, chat, pause and settings file after review. Another client's edit can make a review stale. Reopen the profile and review again if saved settings differ. Only the group flags are saved. Launch-only choices such as a temporary model, vision settings and provider credentials retain their original scope.

![Confirmation for disabling file and terminal access](images/tool-groups-review.png)

## What changes on the next turn

- The next tool catalog reflects the saved groups. Access limits, project selection, required setup and per-use approvals still apply. Enabling memory or skills can include saved notes or a guide index in later model prompts.
- A running turn retains the permissions it started with. The desktop asks you to finish active turns before changing permissions. These commands do not cancel jobs, erase undo checkpoints, clear earlier context or send queued messages. To stop a process, use the existing job controls.
- Other open clients retain their existing settings until they reopen the profile. A queue review under the old settings cannot silently authorize a turn under changed settings.

## What a local check reads

The [MCP](MCP.md) summary reads only a regular, unlinked `mcp.json` of at most 256 KiB from the current profile. It reports the group switch, configuration switch, enabled entries, transport counts and resource and prompt opt-ins. The entry counts describe individual switches even when the overall configuration is off. Server names, endpoints, commands, arguments, headers and variable values are omitted. No environment references are expanded, credentials resolved, programs started or network requests sent. A missing or invalid file is reported locally. An eligible turn must still obtain separate permission to connect and use a server.

The native clients read the skill index and eligible server settings on subsequent turns. `/reload` performs a fresh check and reports stale saved group flags. It doesn't import an environment file, restart tools, replace active settings or load executable plugins.

The upstream [tool commands](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_commands_session_tools.py#L270-L298) reset the session after applying a command-line configuration change. Native changes keep the conversation open and require a separate profile review. The upstream [reload choices](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L302-L303) include environment and server reloads. Native reload commands inspect local settings. Use the separate [manager](McpPicker.md) to change a specific server.

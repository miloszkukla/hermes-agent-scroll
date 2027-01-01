# Manage MCP connections and tools

Use `/mcp manage` in an idle private chat with **Ask** access. The picker changes one server in the active profile. It works in [Avalonia](DesktopMcpPicker.md) and an [interactive terminal](TerminalMcpPicker.md). Create the connection first in [Settings → Connections](MCP.md). Turn on both the profile’s MCP group and the top-level `enabled` flag to make changes.

For a quick count use `/mcp`, `/mcp list`, `/mcp status` or `/reload mcp`. Those [local checks](ToolControls.md) omit aliases and make no connections. Opening the picker shows configured aliases, transports, switches and saved counts, still offline.

![Server aliases and their local settings](images/mcp-servers.png)

## Choose what to change

**Enable or disable a server** to change its switch for future turns. Review and save the change. This leaves the previous tool choices intact and never starts the server. Reopen the picker to inspect a newly enabled server.

**Inspect tools** to see which names a server offers. First check the executable, arguments and working directory or the network destination. A local program runs as your account. Connecting can use credentials configured for this service. A program or network service can have side effects at startup. Approve only a destination you trust.

One [inspection](McpPickerProbe.md) opens a fresh connection, asks for tool names and closes it. Hermes makes no model request, tool call, prompt fetch or resource read during inspection. Other servers remain disconnected. An incomplete list, unsafe name, stale review or empty result gives you no selection to save.

![Choose eligible names after the connection closes](images/mcp-tools.png)

Keep the exact names you want. Listing is required for operations that retrieve an item. On the desktop, clearing a list operation also clears its dependent selection. In the terminal, enter all the numbers you want to keep. Enter `0` to keep none or press Enter with a blank line to cancel.

Check the final before-and-after list and any count of old names that the server no longer offers. Saving removes those unavailable selections and excludes future additions. An empty selection exposes no tools. The original patterns and resource and prompt switches still apply. The [selection rules](McpPickerPolicy.md) explain the native `tools.selected` field and its limits.

![Review the exact change before saving](images/mcp-save.png)

## How long the choice lasts

Saving updates only the selected switch or selection in `mcp.json`. The next eligible turn reads the new settings. A running turn keeps its original tools. Its connection and individual tool approvals never transfer to a later turn. Removing `selected` in the connection editor restores the original pattern behavior.

Keep the chat and profile open while reviewing. Finish pending work first. A background task in the same chat, a changed profile, a new owner or even replacement of a reviewed file by an identical copy can invalidate the review. The manager expires after 15 minutes. If a change conflicts, read [how to recover a policy file](McpPolicyFile.md) and make a fresh decision.

The [offline verification guide](McpPickerVerification.md) exercises isolated local servers, saved choices and running sessions.

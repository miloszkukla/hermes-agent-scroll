# Choose MCP tools in a terminal

Start an attended private chat with `hermes-dotnet --profile research chat` and type `/mcp manage` at an empty prompt. Replace `research` with your profile name. The first screen lists configured server aliases, local or HTTP transport, enabled state, selection count or filters, and resource and prompt settings. Opening it makes no connection.

For a quick offline check, use `/mcp`, `/mcp list`, `/mcp status` or `/reload mcp`. Those [tool controls](ToolControls.md) never open the picker. Configure servers separately using the [MCP guide](MCP.md).

## Inspect one server

1. Enter its number and press Enter. An enabled server offers **1** to inspect eligible tools or **2** to disable it for future turns. A disabled server offers only **1** to enable it for future turns. Enabling or disabling requires a profile save review and makes no connection.
2. To inspect, read the separate startup review. Look at the exact command or endpoint and the requested access. The review identifies configured variable or header names without showing their values. Approving can start the configured program or contact the HTTP server. Declining ends this operation.
3. After an approved connection, read the numbered list. `[x]` marks previously allowed tools. The list retains the server's existing filters and resource and prompt settings. Inspection does not call any listed tool. The inspection client closes after discovery.
4. Type the full set of numbers to keep, for example `1,3`. Separate numbers with commas, without spaces, duplicates or leading zeroes. A row marked `needs 2` requires you to include **2** as well. Pressing Enter alone cancels. Entering `0` on a nonempty list requests no tools. An empty discovery result offers no change.
5. Check the profile, server and exact selection on the save screen. Approve only if they match your intent. When the saved selection already matches, the picker skips the write.

A saved selection replaces this server's previous selection. It drops unavailable choices shown in the count and excludes future additions until you select them. Other servers and existing filters keep their settings. The change applies to future turns in the profile. Running turns keep their existing tools. Reopen `/mcp manage` to inspect another server.

## Review and cancel safely

Use an interactive foreground terminal of at least 72 columns by 14 rows. Each menu or review has five minutes across its pages. For a long review, type the displayed `NEXT` phrase and its six-character code to advance each page. To allow one action, type the displayed `MCP` phrase and its fresh code, then press Enter. Review input is masked. Enter alone or Escape declines. Pasted input cannot authorize a change.

The picker requires Ask access and an idle, private local chat. Finish outstanding work and clear drafts, attachments and queued prompts first. A disabled MCP group or global switch permits an offline listing only. Redirected streams, `--yes`, unattended operation, connected chats, restored commands and queued or pasted commands cannot authorize the picker.

A resize, expired review or changed profile can stop the operation. Check the current configuration before trying again. Losing the foreground terminal ends chat input so leftover keys cannot become a message. If a recovery notice names a temporary file, keep it and `mcp.json` private and inspect both before continuing. Never put credentials into the chat or the numbered prompts.

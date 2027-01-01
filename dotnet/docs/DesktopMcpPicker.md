# Manage MCP servers in a private desktop chat

Type `/mcp manage` directly in an idle private chat with **Ask** access. A blank new chat works. Gateway, group, Codex and managed local model chats cannot open this picker. Opening it sends no prompt, starts no server and creates no conversation. Your saved caption and attachments stay in place.

The list shows the active profile, configured aliases, local or HTTP transport, on/off state, tool selection and resource and prompt settings. **Existing filters** means there is no additional list of selected tools. For an offline summary without server names use `/mcp`, `/mcp list`, `/mcp status` or `/reload-mcp`. None of these commands tests connection health.

## Make one change

- **Enable** or **Disable** opens a review for that server. Check the profile, alias and proposed state before choosing **Save for profile**. This action never connects. To inspect a newly enabled server, reopen `/mcp manage`.
- **Inspect tools** opens a connection review. Check the actual command and arguments or HTTP destination. Variable and header names may appear in this review. Their credentials remain hidden. A local command can run with your permissions. Choose **Connect once** only for a server you trust.
- Hermes asks that server for tool names and closes the connection. It makes no tool call. Use **Tab** to move and **Space** to change a checkbox. A resource read or prompt fetch needs its matching list operation. Clearing the list operation also clears the dependent choice. Checking it again leaves the dependent choice off.
- Choose **Review selection** to compare the previous and proposed states by exact name. Scroll through the entire review. Choose **Save for profile** only if you want these changes on future turns. Running turns keep their existing tools.

Saving a selection keeps the existing include and exclude filters in effect. It also excludes newly advertised tools until you inspect again and select them. Previously selected names missing from this listing are counted and removed on save. Clearing every box in a nonempty listing and saving allows no tools from this server. If inspection returns no eligible tools, the picker leaves the policy alone.

## Cancel or recover

Each review opens with **Cancel** focused. **Esc** dismisses the current review. Cancelling discovery stops the inspection. Closing the checklist discards its unsaved choices. Start again with `/mcp manage` to choose another server. Each connection and each save needs new approval.

If the profile has no servers or MCP is off, check [Settings → Connections → MCP servers](MCP.md). If the MCP tool group is off, inspect `/toolsets` and review any [tool group change](ToolControls.md) separately. The picker cannot enable the whole group, change access mode or edit credentials.

Finish active turns, side questions, reviews and background tasks and resolve held inputs before reopening. Closing the background panel leaves its tasks running. Use `/bg` in the original chat to check or stop them. An unsent side question stays in its panel.

A changed chat, draft, profile or configuration can invalidate an open review. If a save could not be confirmed, check `mcp.json` in the same profile before retrying. If Hermes names a recovery file, inspect it privately alongside `mcp.json`. Both files may contain sensitive configuration.

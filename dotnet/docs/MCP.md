# Connect MCP tools

In **Settings → Connections**, select **Configure** beside **MCP servers**. Paste the profile JSON and choose **Save connection**. The editor checks the settings locally without starting a server or resolving credentials.

You can also edit `mcp.json` in the active profile, beside `settings.json`. The default path is `<LocalApplicationData>/HermesDotNet/profiles/default/mcp.json`. A named profile uses its own directory. Hermes reads the file at the start of each interactive turn in **Ask** mode. Read-only chats, chat-only mode, unattended jobs and workspace-only turns skip MCP.

## Example profile

Choose a server you trust. Replace the sample executable and arguments with the server's actual launch command. For a remote server, substitute its Streamable HTTP endpoint and set the referenced environment variable before launching Hermes. Delete the entry for any transport you don't use.

```json
{
  "enabled": true,
  "mcp_servers": {
    "local-notes": {
      "command": "/opt/notes/bin/notes-mcp",
      "args": ["--stdio"],
      "cwd": "/opt/notes",
      "tools": {
        "include": ["list_*", "search", "read_note"],
        "exclude": "list_private"
      }
    },
    "catalog": {
      "url": "https://catalog.example.org/mcp",
      "headers": {
        "Authorization": "Bearer ${CATALOG_MCP_TOKEN}"
      },
      "connect_timeout": 20,
      "timeout": 120,
      "tools": {
        "include": "lookup"
      }
    }
  }
}
```

Set the top-level `enabled` to `false` to turn off all connections. Each server can also have its own `"enabled": false`. Hermes ignores project-local MCP configuration. It does not import server settings from an existing Python Hermes installation.

## Approvals and credentials

1. Check the launch command or destination in the connection prompt. Approving starts the process or connects to the endpoint and lists tools. A local server runs with your account's permissions and can read files outside the chat workspace. Only start executables you trust.
2. Check the original tool name, server and arguments in each subsequent prompt. Declining a call prevents Hermes from sending it. A timeout or disconnect can leave the outcome unknown. Check for effects before trying again.
3. At the end of the turn Hermes closes the clients and shuts down its child servers. It asks again on the next turn.

Launch arguments are passed individually without a shell. Use a fully qualified executable path or an executable name on the search path. The default working directory is the Hermes application directory. Set `cwd` to an existing absolute directory to change it. The child receives the SDK's default environment allowlist plus explicit `env` entries. To provide a token, add `"env": { "NOTES_TOKEN": "${NOTES_MCP_TOKEN}" }` to the local server entry.

Both `env` and `headers` accept `${NAME}` and `${env:NAME}` references. Missing or empty values skip the server. Keep secrets out of arguments, URLs and tool descriptions. Approval previews mask recognizable credentials. Tool results and definitions may reach the selected model, so only register tools whose data you are willing to share.

## Filters and limits

- Use HTTPS for remote endpoints. Plain HTTP is accepted on loopback. URLs cannot contain credentials, query strings or fragments. HTTP redirects and cookies are disabled.
- Filters match the server's original case-sensitive tool names. Each filter accepts a string or a list. A `*` matches any number of characters and a `?` matches one. An exclusion wins over an inclusion. Omit both filters to discover all eligible tools.
- Provider names follow `mcp__server__tool`. For example, `read_note` from `local-notes` becomes `mcp__local_notes__read_note`. Long and non-ASCII names get a stable suffix. Ambiguous aliases, suspicious instructions and oversized definitions are omitted with a warning.
- The profile supports up to 32 servers in a regular JSON file up to 256 KiB. Duplicate or unrecognized settings invalidate the file. The catalog accepts up to 16 pages per server and 96 tools in total. Narrow your filters if tool definitions use too much model context.
- Connection and discovery share `connect_timeout` in seconds, from 1 to 120 with a default of 20. Each call gets `timeout` in seconds, from 1 to 3,600 with a default of 120. Approval time is separate.
- Calls take JSON objects up to 128,000 characters. Text, embedded text resources, links and structured results are returned in a bounded text response. Results over 64,000 characters are marked as truncated. Binary blocks show an omission notice.

This port implements the tool client for stdio and Streamable HTTP. It leaves out legacy SSE-only endpoints, interactive OAuth, prompt browsing, standalone resource browsing and server-initiated model or user requests. The implementation uses the [official C# MCP SDK](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.2.0) and follows the original [Hermes MCP conventions](https://github.com/miloszkukla/hermes-agent-scroll/tree/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tools/mcp).

## Local verification

From the repository root, run `dotnet test tests/Hermes.Mcp.Tests/Hermes.Mcp.Tests.csproj`. The suite starts a small C# JSON-RPC server as a child process and a loopback HTTP endpoint. Neither needs a provider account, external MCP service or real token.

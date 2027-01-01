# Connect MCP tools, resources and prompts

In **Settings → Connections**, select **Configure** beside **MCP servers**. Paste the profile JSON and choose **Save connection**. The editor checks the settings locally without starting a server or resolving credentials.

You can also edit `mcp.json` in the active profile, beside `settings.json`. The default path is `<LocalApplicationData>/HermesDotNet/profiles/default/mcp.json`. A named profile uses its own directory. Hermes reads the file at the start of each interactive turn in **Ask** mode. Read-only chats, chat-only mode, unattended jobs and workspace-only turns skip MCP.

Use [`/mcp manage`](McpPicker.md) to switch one server on or off, inspect its eligible tools with approval and choose the exact names to keep for future turns. `/mcp status` is an offline summary.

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

1. Check the launch command or destination in the connection prompt. Approving starts the process or connects to the endpoint and lists tools if the server advertises them. A local server runs with your account's permissions and can read files outside the chat workspace. Only start executables you trust.
2. Check the original tool name, server and arguments in each subsequent prompt. Declining a call prevents Hermes from sending it. A timeout or disconnect can leave the outcome unknown. Check for effects before trying again.
3. At the end of the turn Hermes closes the clients and shuts down its child servers. It asks again on the next turn.

Launch arguments are passed individually without a shell. Use a fully qualified executable path or an executable name on the search path. The default working directory is the Hermes application directory. Set `cwd` to an existing absolute directory to change it. The child receives the SDK's default environment allowlist plus explicit `env` entries. To provide a token, add `"env": { "NOTES_TOKEN": "${NOTES_MCP_TOKEN}" }` to the local server entry.

Both `env` and `headers` accept `${NAME}` and `${env:NAME}` references. Missing or empty values skip the server. Keep secrets out of arguments, URLs and tool descriptions. Approval previews mask recognizable credentials. Tool results and definitions may reach the selected model, so only register tools whose data you are willing to share.

## Browse resources and prompts

These utilities are off by default. To enable them for a server, set either or both flags in its `tools` object. For example, replace the `tools` object on `local-notes` with the following to allow just the four utilities.

```json
{
  "resources": true,
  "prompts": true,
  "include": ["list_resources", "read_resource", "list_prompts", "get_prompt"]
}
```

Keep any other tool names you need in `include`. The usual filters apply to the unprefixed utility names. A utility appears only if the server advertises that capability. A server may offer resources or prompts without any ordinary tools. A conflicting provider name removes both candidates. Removing a list operation also removes its associated read or get operation.

The connection approval does not browse resources or prompts. During the same interactive turn, request a list and then inspect a specific entry. Each operation has its own approval. For this sample server, assuming the list returns these exact identifiers, the model can request the following.

| Tool | Arguments | Returned data |
| --- | --- | --- |
| `mcp__local_notes__list_resources` | `{}` | Resource names, URIs, descriptions and MIME types |
| `mcp__local_notes__read_resource` | `{"uri":"note://catalog/Alpha"}` | Text in `result` |
| `mcp__local_notes__list_prompts` | `{}` | Prompt names, descriptions and declared arguments |
| `mcp__local_notes__get_prompt` | `{"name":"draft","arguments":{"topic":"travel"}}` | A description and `messages` with role and content fields |

Use the exact case and spelling from the latest approved list on that connection. A new approved list invalidates its predecessor even if the refresh fails. Server expiry hints and closing the turn also invalidate references. Hermes rechecks references after approval. Supply every required prompt argument as a string and omit undeclared keys. A prompt accepts up to 32 declared arguments of up to 4,096 characters each.

Hermes sends the selected URI only to the approved MCP server. It never follows a returned URL, opens a local resource path or saves a binary block. The server itself may access files or services. Inspect each approval accordingly. Replies are marked as untrusted JSON. Prompt roles remain fields inside the tool result. Hermes does not install a prompt, append its messages to the chat, run returned commands or follow directives automatically. Known secrets are masked. Recognizable injection attempts, unsupported blocks and unsafe identifiers are withheld. These checks cannot identify every sensitive value or misleading instruction.

Utility lists are limited to 16 pages and 128 entries per operation. Ambiguous identifiers, repeated cursors or an oversized result invalidate the list. Resource identifiers are limited to 2,048 characters. A read or get accepts up to 64 blocks and 128,000 text characters. A utility response fits in 64,000 UTF-8 bytes including the JSON wrapper. Long text is clipped after redaction and marked `truncated`. Binary and linked content receives an omission notice. These limits apply after the SDK parses the server reply. Connect only to trusted servers.

## Filters and limits

- Use HTTPS for remote endpoints. Plain HTTP is accepted on loopback. URLs cannot contain credentials, query strings or fragments. HTTP redirects and cookies are disabled.
- Filters match the server's original case-sensitive tool names. Each filter accepts a string or a list. A `*` matches any number of characters and a `?` matches one. An exclusion wins over an inclusion. Omit both filters to discover all eligible tools.
- Provider names follow `mcp__server__tool`. For example, `read_note` from `local-notes` becomes `mcp__local_notes__read_note`. Long and non-ASCII names get a stable suffix. Ambiguous aliases, suspicious instructions and oversized definitions are omitted with a warning.
- The profile supports up to 32 servers in a regular JSON file up to 256 KiB. Duplicate or unrecognized settings invalidate the file. The catalog accepts up to 16 pages per server and 96 tools in total. Narrow your filters if tool definitions use too much model context.
- Connection and discovery share `connect_timeout` in seconds, from 1 to 120 with a default of 20. Each call gets `timeout` in seconds, from 1 to 3,600 with a default of 120. Approval time is separate.
- Calls take JSON objects up to 128,000 characters. Ordinary tool calls return text, embedded text resources, links and structured results in a bounded text response. Results over 64,000 characters are marked as truncated. Binary blocks show an omission notice.

This port supports stdio and Streamable HTTP. It leaves out legacy SSE-only endpoints, interactive OAuth, resource templates, subscriptions and server-initiated model or user requests. The implementation uses the [official C# MCP SDK](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.2.0) and follows the original [Hermes MCP conventions](https://github.com/miloszkukla/hermes-agent-scroll/tree/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tools/mcp).

## Local verification

From the repository root, run `dotnet test tests/Hermes.Mcp.Tests/Hermes.Mcp.Tests.csproj -c Release`. The suite starts a small C# JSON-RPC server as a child process and a loopback HTTP endpoint. Neither needs a provider account, external MCP service or real token.

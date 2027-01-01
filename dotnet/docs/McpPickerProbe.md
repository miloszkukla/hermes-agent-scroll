# Inspecting tools on one MCP server

Open `/mcp manage` from an idle private chat with Ask access. Opening the manager reads local policy. Choosing an enabled server for inspection starts a separate approval. Check the full destination, program, arguments and working directory before agreeing. The review shows configured environment or header names and variable references. It omits their values.

**Only approve local programs you trust.** A stdio server runs with your account's permissions. Starting it can have effects of its own. An HTTP server can see the connection and any credentials configured for it. Neither operation needs to contact your model.

## What inspection does

One approval covers one fresh connection to the exact selected server. The picker checks the profile and chat around approval, before starting, before protocol sends and before accepting results. It resolves configured variables only after approval. If another review is needed, reopen the manager. A declined connection starts no program or request.

The client uses MCP initialization with the `2025-11-25` protocol version and advertises no interactive capabilities. It requests pages of `tools/list` only when the server advertises tools. It has no model access, sampling, roots, elicitation, tool execution, prompt retrieval or resource reading. A server request, a catalog-change notice during enumeration, an unexpected response or an ambiguous eligible name invalidates the probe. There is no automatic second handshake or alternate transport. An HTTP redirect is refused. The temporary client closes before the picker returns a list.

## Reading the result

The list contains eligible raw names. Existing case-sensitive include and exclude patterns still apply. The picker hides unsupported names, suspicious or oversized definitions, and names or wire aliases that expose known private values. It never presents server descriptions, schemas, messages or diagnostics. Explicit environment and header values are treated as private during inspection. Short boolean flags match entire values, so a flag of `1` still allows an unrelated name such as `report1`. Servers can transform or encode data in arbitrary ways. Name screening cannot make an untrusted executable safe.

The checkboxes initially reflect exact membership in the saved selection. With no saved selection, every eligible name starts checked. A count reports previously selected names missing from this result. A saved empty selection permits nothing. Saving a subset excludes future additions until you review a fresh list.

Opted-in resource and prompt helpers appear only when advertised and permitted. `read_resource` needs `list_resources`, and `get_prompt` needs `list_prompts`. These names are reserved for the corresponding helper group while that group is enabled. Inspecting their names does not list any prompts or resources.

Inspecting makes no configuration change. Saving requires a separate approval. Existing turns retain their own catalog. A future turn still has its ordinary connection and per-call checks. A successful review does not guarantee availability on another connection or leave the reviewed server running.

## Bounds and failures

The discovery deadline is the configured connection timeout capped at 60 seconds. The picker accepts up to 16 pages, 1,536 raw entries and 96 eligible tools including helpers. It refuses a partial list if another eligible row would exceed the limit. Narrow the existing filters in the configuration and inspect again. Cursors must be distinct, nonblank, free of control characters and at most 1,024 UTF-8 bytes.

The decoded SDK projection is limited to 128 messages, 65,536 metadata nodes, nesting depth 32 and a 4 MiB aggregate metadata budget. These checks cover hidden and excluded fields after the SDK decodes each message. They do not cap a server process's memory or how much data the transport might buffer before decoding. A failed, cancelled or stale probe returns no choices and no approval to save.

See [picker policy](McpPickerPolicy.md) for the selection rules and [verification](McpPickerVerification.md) for isolated process and HTTP checks.

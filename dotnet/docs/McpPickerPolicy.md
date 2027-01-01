# Choose MCP tools per server

Run `/mcp manage` in an idle private chat with Ask access. The picker reads the selected profile’s `mcp.json`. Opening the list validates even disabled entries, including tool filters. It does not check the filesystem for executables, resolve variables, start programs or contact servers. You can see names, local or HTTP transport, enabled state, resource and prompt settings and the number of selected names. The count describes the saved policy. It does not establish that a server is running or still offers those tools.

To change one server, review its name and proposed enablement or tool selection. The MCP tool group and top-level `enabled` must be on. Enable a disabled server before inspecting its tools. Discovery requires its own [connection approval](McpPickerProbe.md). Saving requires a separate [policy approval](McpPolicyFile.md). The change affects future connections. It grants no permission to run a tool. Ordinary `/mcp` status stays offline.

## How a selection works

Suppose a server already allows tools matching `read-*` and excludes `read-private*`. Choosing two names can produce this `tools` object.

```json
{
  "include": "read-*",
  "exclude": ["read-private*"],
  "selected": ["read-summary", "read-notes"]
}
```

* Without `selected`, the existing include and exclude patterns apply as before.
* An empty `selected` array allows no tools on that server. The server remains enabled for separately approved discovery.
* A nonempty array permits only exact, case-sensitive raw names that also pass the existing filters. In the example, `read-summary` is eligible. A newly advertised `read-details` stays unavailable until selected. A name excluded by a pattern stays blocked even if someone manually adds it to the array.
* Discovery looks beyond the saved selection while applying the existing filters. Review the complete replacement list before saving. Names no longer offered cannot be checked and are omitted from the replacement. There is no bulk reset.
* Resource and prompt utilities still require explicit opt-in and matching server capabilities. The built-in `read_resource` requires `list_resources`, and `get_prompt` requires `list_prompts`. Removing a list operation also removes its dependent utility.

## Validation and compatibility

The picker accepts names of 1–256 ASCII letters, digits, dots, slashes, dashes or underscores. It rejects recognizable credentials, ambiguous server prefixes and names that collapse to the same provider alias, such as `a-b` and `a_b`. Choose distinct aliases before managing that profile. Existing unmasked profiles can continue to use Unicode names in ordinary sessions.

The selection accepts at most 96 unique names. A null value, a wildcard, a duplicate or an unsupported name makes that selection invalid. Hermes refuses the affected tools instead of falling back to unrestricted access. Older native clients with strict configuration parsing reject the new field. Keep clients sharing a profile on a version that supports `selected`.

The picker edits only that server’s `enabled` or `tools.selected` value. It can add a missing field or `tools` object. It preserves unrelated bytes, including whitespace, escaped property names, variable references, filters and other servers. Both input and result must pass validation. Duplicate decoded properties, unsupported configuration fields and JSON over 256 KiB are rejected. See [MCP configuration](MCP.md) for the underlying connection policy.

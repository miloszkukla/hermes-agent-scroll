# Verify the MCP picker with disposable peers

Run the integration tests from the repository root with .NET 11. The tests use the MCP SDK, a temporary profile, a Kestrel endpoint on an ephemeral IPv4 loopback port and the test project's own .NET stdio peer. The fixture needs no credentials, model or external server. After package restore the suite runs offline.

```sh
DOTNET_PROCESSOR_COUNT=1 dotnet test tests/Hermes.Mcp.Tests/Hermes.Mcp.Tests.csproj \
  -c Release -m:1 --disable-build-servers -warnaserror --filter FullyQualifiedName~McpPickerIntegration
```

## Expected results

- Opening the offline inventory makes no requests. An approved discovery opens only the chosen server, reads both catalog pages and releases its session. The second server receives no request. The HTTP peer records initialization, listing, invocation and session deletion separately.
- If ownership changes after the first page, the probe closes without requesting the second page. The previously open session stays connected and can still use its tools.
- A saved selection narrows the original include and exclude patterns. A new session contains only the allowed provider tools. A previously open session can still use its original catalog, with separate approval for every invocation.
- A new tool starts unchecked. A removed raw name contributes to the unavailable count. Replacing `echo-value` with `echo_value` does not transfer permission, even though both yield the same provider alias. Disabling and re-enabling the server preserves the saved selection.
- A probe lists eligible resource and prompt utilities without retrieving resources or prompts. Selecting no tools exposes none on the next turn. Individual reads still need a successful list on that same live connection. A manually edited selection that omits the corresponding list grants no utility read.
- Declining a local probe leaves the fixture unstarted. Cancelling a blocked list reaps the child. A log message stays out of the result. A catalog-change notification during discovery invalidates the probe. Neither notification triggers a tool call or automatic rediscovery.

The tests write the policy projection directly into their disposable `mcp.json` before opening a fresh normal session. This isolates the policy, SDK and runtime behavior. The application tests cover the separate save review, stale profile checks and file replacement. These tests do not authorize any real configured peer.

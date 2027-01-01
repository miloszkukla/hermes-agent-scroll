using System.Text;
using Hermes.Core;
using Hermes.Mcp;
using Hermes.Application;

namespace Hermes.Cli;

internal sealed class TerminalMcpPicker(McpManager manager, TerminalMcpScreen screen, Func<bool> current,
    Func<string, string> redact, CancellationToken token)
{
    private const string Cancelled = "MCP management cancelled. Nothing was saved.";
    private const string Declined = "MCP permission declined. Nothing was saved.";
    private const string Saved = "MCP settings saved for future turns in this profile. Running turns keep their existing tools.";

    internal async Task<string> RunAsync()
    {
        Check();
        var inventory = manager.Inventory;
        if (!SafeName(manager.ProfileName) || inventory.Servers.Count > 32)
            throw new InvalidDataException();
        var rows = new List<string>();
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var server in inventory.Servers)
        {
            if (!SafeName(server.Name) || !aliases.Add(server.Name) || server.SelectedCount is < 0 or > 96)
                throw new InvalidDataException();
            string policy = server.SelectedCount is int count ? $"{count} selected" : "configured filters";
            rows.Add($"{rows.Count + 1}   {server.Name}   {(server.Local ? "local" : "HTTP")}   {State(server.Enabled)}   {policy}" +
                $"   resources {State(server.Resources)}   prompts {State(server.Prompts)}");
        }

        string title = $"Profile   {manager.ProfileName}\nServer settings for future turns. Listing is offline.";
        if (rows.Count == 0) return title + "\nNo MCP servers are configured.";
        string list = title + "\n\n" + string.Join('\n', rows);
        if (!manager.GroupEnabled || !inventory.Enabled)
            return list + (manager.GroupEnabled ? "\nMCP is disabled in this profile." : "\nThe MCP tool group is disabled.");

        var choice = await screen.ChooseAsync(list, "Server number or Enter to cancel.", rows.Count, false, token);
        if (choice == null) return Cancelled;
        Check();
        var selected = inventory.Servers[choice[0]];
        string actions = selected.Enabled
            ? "1   Inspect eligible tools with one approved connection.\n2   Disable this server for future turns."
            : "1   Enable this server for future turns without connecting now.";
        choice = await screen.ChooseAsync(rows[choice[0]] + "\n\n" + actions, "Action number or Enter to cancel.",
            selected.Enabled ? 2 : 1, false, token);
        if (choice == null) return Cancelled;
        Check();
        if (!selected.Enabled || choice[0] == 1)
        {
            bool saved = await ReviewedAsync("mcp_policy", selected,
                approve => manager.SetEnabledAsync(selected, !selected.Enabled, approve, token), result => result);
            return saved ? Saved : Declined;
        }

        var probe = await ReviewedAsync("mcp_connect", selected,
            approve => manager.ProbeAsync(selected, approve, token), result => result != null);
        if (probe == null) return Declined;
        return await ChooseToolsAsync(selected, probe);
    }

    private async Task<string> ChooseToolsAsync(McpServerInfo server, McpToolList probe)
    {
        if (probe.Tools.Count > 96 || probe.Unavailable is < 0 or > 96) throw new InvalidDataException();
        if (probe.Tools.Count == 0)
            return $"No eligible tools. Unavailable previous selections   {probe.Unavailable}. Nothing was saved.";
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < probe.Tools.Count; i++)
            if (!SafeName(probe.Tools[i].Name) || !positions.TryAdd(probe.Tools[i].Name, i))
                throw new InvalidDataException();

        var lines = new List<string>
        {
            $"Profile   {manager.ProfileName}   Server   {server.Name}",
            "[x] previously allowed   [ ] off",
            "Saving replaces this server's selection. Future additions stay off."
        };
        if (probe.Unavailable > 0) lines.Add($"Unavailable previous selections   {probe.Unavailable}. Saving drops them.");
        foreach (var tool in probe.Tools)
        {
            string dependency = "";
            if (tool.Requires is { } required)
            {
                if (!positions.TryGetValue(required, out int index) || probe.Tools[index].Requires != null)
                    throw new InvalidDataException();
                dependency = $"   needs {index + 1} ({required})";
            }
            lines.Add($"{positions[tool.Name] + 1}   {(tool.Selected ? "[x]" : "[ ]")}   {tool.Name}{dependency}");
        }
        var indices = await screen.ChooseAsync(string.Join('\n', lines),
            "Tool numbers (1,3) or 0 for none. Enter alone cancels.", probe.Tools.Count, true, token);
        if (indices == null) return Cancelled;
        var names = indices.Select(i => probe.Tools[i].Name).ToArray();
        if (indices.Any(i => probe.Tools[i].Requires is { } dependency && !names.Contains(dependency, StringComparer.Ordinal)))
            return "A required list operation was omitted. Nothing was saved. Reopen /mcp manage and include both numbers.";
        if (probe.Unavailable == 0 && server.SelectedCount == names.Length &&
            probe.Tools.All(tool => tool.Selected == names.Contains(tool.Name, StringComparer.Ordinal)))
            return "The selected MCP tools are unchanged. Nothing was saved.";
        bool saved = await ReviewedAsync("mcp_policy", server,
            approve => manager.SelectToolsAsync(server, probe, names, approve, token), result => result);
        return saved ? Saved : Declined;
    }

    private bool SafeName(string name) => name is { Length: > 0 and <= 256 } &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '/') && redact(name) == name;

    private static string State(bool enabled) => enabled ? "on" : "off";

    private void Check()
    {
        token.ThrowIfCancellationRequested();
        screen.Check();
        if (!current()) throw new InvalidOperationException();
    }

    private async Task<T> ReviewedAsync<T>(string expected, McpServerInfo server, Func<ApprovalHandler, Task<T>> run,
        Func<T, bool> succeeded)
    {
        const int fresh = 0, pending = 1, approved = 2, declined = 3, closed = 4;
        int state = fresh;
        using var lifetime = new CancellationTokenSource();
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Review(ApprovalRequest request, CancellationToken owner)
        {
            token.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref state, pending, fresh) != fresh) throw new InvalidOperationException();
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, owner);
                return await DecideAsync(request, linked.Token);
            }
            finally { restored.TrySetResult(); }
        }

        async Task<bool> DecideAsync(ApprovalRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Check();
            string prefix = $"Profile   {manager.ProfileName}\nServer   {server.Name}\n";
            if (request.ToolName != expected ||
                request.Description.Length is < 1 or > 100 || !request.Description.All(char.IsAscii) ||
                !request.Details.StartsWith(prefix, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(request.Details[prefix.Length..]) ||
                Encoding.UTF8.GetByteCount(request.Details) > 32 * 1024 || request.Details.Count(c => c == '\n') >= 256 ||
                !TerminalReviewScreen.Visible(request.Description) || !TerminalReviewScreen.Visible(request.Details, lines: true))
                throw new InvalidOperationException();
            string text = $"{request.Description}\n\n{request.Details}";
            if (redact(text) != text) throw new InvalidOperationException();
            bool accepted = await screen.ConfirmAsync(text, ct);
            ct.ThrowIfCancellationRequested();
            Check();
            if (redact(text) != text || Interlocked.CompareExchange(ref state, accepted ? approved : declined, pending) != pending)
                throw new InvalidOperationException();
            return accepted;
        }

        try
        {
            Check();
            var result = await run(Review);
            Check();
            if (Volatile.Read(ref state) != (succeeded(result) ? approved : declined))
                throw new InvalidOperationException();
            return result;
        }
        finally
        {
            // A cancelled manager may stop awaiting its callback. The editor must
            // not reclaim the keyboard until the temporary screen has closed.
            if (Interlocked.Exchange(ref state, closed) != fresh)
            {
                try { await lifetime.CancelAsync(); }
                finally { await restored.Task; }
            }
        }
    }
}

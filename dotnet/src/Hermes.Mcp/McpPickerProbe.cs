using System.Globalization;
using System.Text;
using Hermes.Context;
using Hermes.Core;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Hermes.Mcp;

public sealed partial class McpSession
{
    private sealed class ProbeRefusal(string message) : Exception(message);

    internal static Task<McpToolList?> ProbeToolsAsync(string json, string server, ApprovalHandler approval,
        Func<string, string> redact, Action current, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(redact);
        ArgumentNullException.ThrowIfNull(current);
        token.ThrowIfCancellationRequested();
        // Keep SDK startup and teardown independent of any captured UI context.
        return Task.Run(async () =>
        {
            void Check()
            {
                token.ThrowIfCancellationRequested();
                current();
                token.ThrowIfCancellationRequested();
            }

            try
            {
                Check();
                var inventory = McpPickerPolicy.Inspect(json);
                if (!inventory.Enabled || !inventory.Servers.Any(item => item.Enabled && item.Name == server))
                    throw new ProbeRefusal("Choose an enabled MCP server from this profile.");
                var profile = McpConfiguration.Parse(json);
                var settings = profile.McpServers[server];
                var secrets = new McpPickerSecrets(profile);
                var review = ProbeReview(server, settings, redact, secrets);
                Check();
                bool granted = await approval(review, token).WaitAsync(token).ConfigureAwait(false);
                Check();
                if (!granted) return null;
                // Recheck the exact review before resolving any variables.
                if (ProbeReview(server, settings, redact, secrets) != review) throw Unreviewable();
                var result = await ListForPickerAsync(server, settings, profile, redact, secrets, Check, token).ConfigureAwait(false);
                foreach (var item in result.Tools)
                {
                    var folded = McpPickerPolicy.Alias(item.Name);
                    var alias = WireName(server, item.Name);
                    if (redact(item.Name) != item.Name || redact(folded) != folded || redact(alias) != alias) throw Unreviewable();
                }
                Check();
                return result;
            }
            catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
            catch (ProbeRefusal ex) { throw new InvalidOperationException(ex.Message); }
            catch (MissingVariableException)
            {
                throw new InvalidOperationException("A configured MCP environment variable is missing. Check this server's settings.");
            }
            catch (Exception)
            {
                // Transport, peer, callback and JSON errors may contain private values.
                throw new InvalidOperationException("Could not inspect this MCP server. Check your profile and reopen the manager.");
            }
        }, token);
    }

    private static ProbeRefusal Unreviewable() =>
        new("The MCP connection details cannot be displayed safely. Check the configuration before continuing.");

    private static ApprovalRequest ProbeReview(string name, ServerConfig server, Func<string, string> redact,
        McpPickerSecrets secrets)
    {
        var request = server.StartupRequest(name);
        string details = request.Details.ReplaceLineEndings("\n") +
            "\nThis inspection lists eligible names only. Saving requires separate approval.";
        string summary = request.Description + "\n" + details;
        if (Encoding.UTF8.GetByteCount(summary) > 31_500 || summary.Count(c => c == '\n') >= 244)
            throw Unreviewable();
        Validate(summary, lines: true);
        Validate(name);
        Validate(McpPickerPolicy.Alias(name));
        foreach (var key in server.Env.Keys.Concat(server.Headers.Keys)) Validate(key);
        if (server.Command != null)
        {
            Validate(server.Command);
            Validate(server.Cwd ?? AppContext.BaseDirectory);
            foreach (string argument in server.Args) Validate(argument);
        }
        else
        {
            var url = server.Url!;
            for (int pass = 0; ; pass++)
            {
                Validate(url);
                if (!url.Contains('%')) break;
                var decoded = Uri.UnescapeDataString(url);
                if (decoded == url) break;
                if (pass == 4) throw Unreviewable();
                url = decoded;
            }
        }
        return request with { Details = details };

        void Validate(string value, bool lines = false)
        {
            foreach (var rune in value.EnumerateRunes())
            {
                if (lines && rune.Value == '\n') continue;
                if (rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or
                    UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ||
                    Rune.GetUnicodeCategory(rune) is UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse ||
                    rune.Value is 0x034f or 0x115f or 0x1160 or 0x17b4 or 0x17b5 or 0x2800 or 0x3164 or 0xffa0 or
                        >= 0xfe00 and <= 0xfe0f or >= 0xe0100 and <= 0xe01ef or >= 0x180b and <= 0x180f)
                    throw Unreviewable();
            }
            if (secrets.Contains(value) || SecretRedactor.Redact(value) != value || redact(value) != value ||
                SystemPromptBuilder.ContainsSuspiciousInstructions(value)) throw Unreviewable();
        }
    }

    private static async Task<McpToolList> ListForPickerAsync(string name, ServerConfig server,
        McpConfiguration profile, Func<string, string> redact, McpPickerSecrets secrets, Action current, CancellationToken token)
    {
        var limit = TimeSpan.FromSeconds(Math.Min(server.ConnectTimeout, 60));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(limit);
        var ct = lifetime.Token;
        McpClient? client = null;
        HttpClient? http = null;
        ProbeTransport? probe = null;
        HashSet<string> resolved = new(StringComparer.Ordinal);
        try
        {
            current();
            var transport = server.CreateTransport(name, resolved, out http, privateValues: true);
            probe = new ProbeTransport(transport, current, lifetime);
            foreach (var value in resolved) secrets.Add(value);
            // Expanded values are known only after approval. Refuse an overlap
            // with the launch shown, before the SDK opens a single connection.
            _ = ProbeReview(name, server, redact, secrets);
            client = await McpClient.CreateAsync(probe, new McpClientOptions
            {
                ClientInfo = new() { Name = "Hermes", Version = "1.0" },
                // Pin the initialization handshake. Automatic discovery can retry
                // with a second revision and is inappropriate for a one-shot review.
                ProtocolVersion = "2025-11-25",
                InitializationTimeout = limit,
                Capabilities = new()
            }, cancellationToken: ct).ConfigureAwait(false);

            var catalog = new ProbeCatalog(profile, name, server.Tools, redact, secrets);
            if (client.ServerCapabilities.Tools != null)
            {
                HashSet<string> cursors = new(StringComparer.Ordinal);
                string? cursor = null;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    var page = await client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, ct)
                        .ConfigureAwait(false);
                    foreach (var tool in page.Tools)
                    {
                        ct.ThrowIfCancellationRequested();
                        catalog.Consider(tool);
                    }
                    cursor = page.NextCursor;
                    if (cursor != null && (string.IsNullOrWhiteSpace(cursor) || cursor.Any(char.IsControl) ||
                        Encoding.UTF8.GetByteCount(cursor) > 1024 || !cursors.Add(cursor) || cursors.Count >= 16))
                        throw new ProbeRefusal("This MCP server did not return a complete, bounded tool list.");
                } while (cursor != null);
            }
            var result = catalog.Complete(client.ServerCapabilities);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            try
            {
                if (client != null) await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    if (probe != null) await probe.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    http?.Dispose();
                    resolved.Clear();
                }
            }
            if (probe?.Rejected == true)
                throw new ProbeRefusal("The MCP catalog changed or exceeded inspection limits. Inspect it again before saving.");
            if (ct.IsCancellationRequested)
                throw new ProbeRefusal("MCP inspection timed out. Check the server and inspect again.");
        }
    }
}

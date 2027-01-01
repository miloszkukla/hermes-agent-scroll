using Hermes.Application;
using Hermes.Context;
using Hermes.Gateway;
using Hermes.Messaging;
using Hermes.Runtime;
using Hermes.Server;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    internal Func<string?> GetApiKey { get; init; } = () => Environment.GetEnvironmentVariable("API_SERVER_KEY");

    private string ApiKey() =>
        GetApiKey() is { Length: > 0 } key ? key :
            throw new InvalidOperationException("Set API_SERVER_KEY for the local API.");

    private int Port() => (_args.Number("port") ?? 8642) is >= 1 and <= 65535 and var port ? port :
        throw new ArgumentException("Choose a port from 1 to 65535.");

    private Uri Origin()
    {
        if (_args.Get("origin") is not { } address)
            return new Uri($"http://127.0.0.1:{Port()}");
        if (_args.Has("port") || !Uri.TryCreate(address, UriKind.Absolute, out var origin))
            throw new ArgumentException("Supply either --port or an absolute --origin URL.");
        return origin;
    }

    private async Task<int> ServeAsync(CancellationToken token)
    {
        string? workspace = _args.Get("workspace") is { } path ? Workspace(path) : null;
        var members = _args.Get("group-profiles")?.Split(',', StringSplitOptions.TrimEntries);
        if (members != null)
        {
            var known = _host.Profile.Names().ToHashSet(StringComparer.Ordinal);
            if (members.Length is < 2 or > 6 || members.Distinct(StringComparer.OrdinalIgnoreCase).Count() != members.Length ||
                members.Any(member => !known.Contains(member)))
                throw new ArgumentException("Supply two to six distinct existing names for --group-profiles.");
            diagnostics.WriteLine("Shared room text goes to each selected member’s configured provider and can incur charges.");
        }
        string? webhookConfig = _args.Get("webhooks") is { } config ? Path.GetFullPath(config) : null;
        string? a2aConfig = _args.Get("a2a") is { } file ? Path.GetFullPath(file) : null;
        bool allowDelegation = _args.Has("allow-delegation");
        if (allowDelegation)
            diagnostics.WriteLine("WebSocket clients can approve read-only subagents in the shared workspace. Additional model calls may incur charges.");
        bool allowBackground = _args.Has("allow-background");
        if (allowBackground)
            diagnostics.WriteLine("WebSocket clients can start background jobs and reviews with read-only workspace access. Additional model calls may incur charges.");
        await HermesApi.RunAsync(_host, ApiKey(), Port(), token, workspace, members, webhookConfig, a2aConfig, allowDelegation, allowBackground);
        return 0;
    }

    private async Task<int> AttachAsync(CancellationToken token)
    {
        if (!_args.Json)
            throw new ArgumentException("gateway attach requires --json. Its output contains a private, single-use grant.");
        try
        {
            var grant = await GatewayClient.GetNativeGrantAsync(Origin(), ApiKey(), token);
            if (_args.Get("profile") is { } profile &&
                (!grant.TryGetProperty("endpoint", out var endpoint) || JsonField(endpoint, "profile_name") != profile))
                throw new InvalidOperationException("The running gateway did not confirm the requested profile.");
            output.WriteLine(grant.GetRawText());
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            Emit(new { reason_code = "not_ready" });
            diagnostics.WriteLine("Gateway unavailable — " + SafeError(ex));
            return 1;
        }
    }

    private async Task<int> MessagingAsync(CancellationToken token)
    {
        if (_args.Action is "" or "status" or "list")
        {
            var adapters = MessagingHost.ConfiguredPlatforms(_host.Settings.Transcription);
            return Print(adapters, adapters.Count == 0 ? "No messaging adapters configured. See docs/Messaging.md."
                : string.Join('\n', adapters));
        }
        if (_args.Action != "run")
            throw new ArgumentException("Use messaging status or messaging run. See docs/Messaging.md.");
        bool IsPaused() => _host.Pause.IsPaused;
        var route = new MessagingConversations(_host.Profile.Home, _host.Settings, createProvider, isPaused: IsPaused,
            transferOwner: _host);
        await MessagingHost.RunAsync(Path.Combine(_host.Profile.Home, "messaging.db"), route.CreateAsync,
            route.RespondAsync, token, log: text => diagnostics.WriteLine(Clean(SecretRedactor.Redact(text))),
            transcription: _host.Settings.Transcription, usage: route.UsageAsync, control: route.ControlAsync, isPaused: IsPaused,
            transfer: route.TransferAsync);
        return 0;
    }
}

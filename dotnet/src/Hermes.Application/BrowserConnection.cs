using System.Security.Cryptography;
using System.Text;
using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;
using Hermes.Tools;
using Hermes.Web;

namespace Hermes.Application;

internal enum BrowserAction { Status, Connect, Disconnect }

internal static class BrowserCommand
{
    internal const string Usage = "Use /browser status, /browser connect or /browser disconnect. Browser addresses and profiles are unsupported.";
    internal const string Disconnected = "Public reader disconnected. Per-turn web tools still follow this profile’s settings.";

    internal static BrowserAction Parse(string argument)
    {
        if (argument.Any(char.IsControl)) throw new ArgumentException(Usage);
        return argument.Trim().ToLowerInvariant() switch
        {
            "" or "status" => BrowserAction.Status,
            "connect" => BrowserAction.Connect,
            "disconnect" => BrowserAction.Disconnect,
            _ => throw new ArgumentException(Usage)
        };
    }
}

// The client owns this capability. A session ID, an approval callback or the
// existence of an open connection alone never enables it for a turn.
internal sealed class BrowserConnection : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly byte[] _credential;
    private readonly ProviderOptions _route;

    internal BrowserConnection(AgentHost host, WebReader reader, LiveBoundary? chat, string? workspace,
        Preferences settings, ProviderOptions route, DateTimeOffset opened, string destination)
    {
        Host = host;
        Reader = reader;
        Boundary = chat;
        Workspace = workspace;
        Settings = settings;
        Opened = opened;
        Destination = destination;
        _credential = Fingerprint(route);
        _route = route with { ApiKey = null };
    }

    private static byte[] Fingerprint(ProviderOptions options) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(options.ApiKey ?? ""));

    internal AgentHost Host { get; }
    internal WebReader Reader { get; }
    internal LiveBoundary? Boundary { get; set; }
    internal string? Workspace { get; }
    internal Preferences Settings { get; }
    internal DateTimeOffset Opened { get; }
    internal string Destination { get; }
    internal string Model => _route.Model;
    internal CancellationToken ClosedToken => _stop.Token;
    internal bool Closed => Reader.Closed || _stop.IsCancellationRequested;
    internal string? SessionId => Boundary?.SessionId;
    internal int PageCount => Reader.PageCount;
    internal string Status => Closed ? BrowserCommand.Disconnected :
        $"Public reader connected · {PageCount} of 8 pages · {Destination}";

    internal bool SameRoute(ProviderOptions route) =>
        route with { ApiKey = null } == _route && CryptographicOperations.FixedTimeEquals(Fingerprint(route), _credential);

    public void Dispose()
    {
        Reader.Dispose();
        _ = _stop.CancelAsync();
        Host.ReleaseBrowser(this);
    }

    public override string ToString() => "Private public-page reader";
}

public sealed partial class AgentHost
{
    private readonly HashSet<BrowserConnection> _browsers = [];
    private bool _browsersClosed;

    internal void ReleaseBrowser(BrowserConnection connection)
    {
        lock (_settingsLock) _browsers.Remove(connection);
    }

    private void CloseBrowsers()
    {
        BrowserConnection[] copies;
        lock (_settingsLock)
        {
            _browsersClosed = true;
            copies = [.. _browsers];
        }
        foreach (var connection in copies) connection.Dispose();
    }

    private static InvalidOperationException ReaderChanged() =>
        new("The reader, chat, model or permissions changed. Disconnect and review /browser connect again.");

    private ProviderOptions BrowserRoute(LiveBoundary? chat, string model)
    {
        if (_browsersClosed || _apiPin != null || _localChat != null || _settings.Access != AccessMode.Ask ||
            !_settings.Allows(Toolset.Web))
            throw new InvalidOperationException("The public reader requires a private chat, Ask access and the Web tool group.");
        if (Profile.Load() with { LastSession = _persisted.LastSession } != _persisted ||
            string.IsNullOrWhiteSpace(model) || model.Length > 512 || model.Any(char.IsControl) ||
            chat != null && (chat.Automatic || chat.Route != RouteFor(_settings) || model != (chat.Model ?? _settings.Model)))
            throw ReaderChanged();
        var route = _settings.Provider(_temporaryKey, model);
        if (ClientFor(route) != _client)
            throw new InvalidOperationException("Use an API key or a local API endpoint for the connected public reader.");
        return route;
    }

    internal async Task<BrowserConnection?> ConnectBrowserAsync(string? sessionId, string? workspace, string? model,
        ApprovalHandler approve, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(approve);
        Pause.EnsureRunning();
        token.ThrowIfCancellationRequested();
        var opened = DateTimeOffset.UtcNow;
        LiveBoundary? before;
        ProviderOptions route;
        Preferences settings;
        string[] secrets;
        string destination;
        lock (_settingsLock)
        {
            before = sessionId == null ? null : Store.ReadLiveBoundary(sessionId);
            if (before != null && (before.Workspace != workspace || before.Queued || ChatInUse(before.SessionId)))
                throw new InvalidOperationException("Finish pending work before connecting the public reader.");
            settings = _settings;
            route = BrowserRoute(before, model ?? before?.Model ?? settings.Model);
            secrets = KnownSecrets(settings, route.ApiKey);
            destination = $"{route.Model} · {RouteFor(settings).Origin}";
            if (WorkspaceReferences.HasHiddenControls(destination) || SecretRedactor.Redact(destination, secrets) != destination)
                throw ReaderChanged();
        }
        var reader = await WebReader.CreateAsync(Profile.Home, secrets, token).ConfigureAwait(false);
        var connection = new BrowserConnection(this, reader, before, workspace, settings, route, opened, destination);
        bool registered = false;
        try
        {
            var review = new ApprovalRequest("browser_connect", "Keep public web pages in memory for this private chat?",
                $"Model   {destination}\n\n" +
                "Keep up to eight public HTTPS pages across your direct text turns. No existing browser, cookies or signed-in tabs are used.\n\n" +
                "Review each reader action and the exact snapshot before it goes to the model. Shared text and links stay in chat history. " +
                "Search and extraction have separate approvals. Disconnect clears reader memory and stops any attached turn.");
            if (!await approve(review, token).ConfigureAwait(false)) return null;
            await reader.CheckCurrentAsync(() =>
            {
                lock (_settingsLock)
                    return KnownSecrets(_settings, CheckBrowserSettings(connection).ApiKey);
            }, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Pause.EnsureRunning();
            lock (_settingsLock)
            {
                if (_browsers.Count >= 8) throw new InvalidOperationException("Disconnect an existing reader first.");
                if (before != null && (ChatInUse(before.SessionId) || Store.ReadLiveBoundary(before.SessionId) != before))
                    throw ReaderChanged();
                CheckBrowserSettings(connection);
                _browsers.Add(connection);
                registered = true;
            }
            return connection;
        }
        finally { if (!registered) connection.Dispose(); }
    }

    private ProviderOptions CheckBrowserSettings(BrowserConnection connection)
    {
        if (connection.Host != this || connection.Closed ||
            _settings with { LastSession = connection.Settings.LastSession } != connection.Settings)
            throw ReaderChanged();
        var route = BrowserRoute(connection.Boundary, connection.Model);
        if (!connection.SameRoute(route)) throw ReaderChanged();
        return route;
    }

    private string[] BrowserSecrets(BrowserConnection connection)
    {
        Pause.EnsureRunning();
        lock (_settingsLock)
        {
            var route = CheckBrowserSettings(connection);
            var expected = connection.Boundary ?? throw ReaderChanged();
            var now = Store.ReadLiveBoundary(expected.SessionId);
            if (now with { Queued = expected.Queued } != expected) throw ReaderChanged();
            return KnownSecrets(_settings, route.ApiKey);
        }
    }

    private void BindBrowser(BrowserConnection connection, string sessionId)
    {
        lock (_settingsLock)
        {
            var chat = Store.ReadLiveBoundary(sessionId);
            if (chat.Queued || chat.Automatic || connection.Host != this || connection.Closed || !_browsers.Contains(connection) ||
                chat.Workspace != connection.Workspace || (connection.Boundary is { } prior ? prior != chat :
                    chat.LastSequence != 0 || chat.CreatedAt < connection.Opened || Store.Get(sessionId)?.ParentId != null))
                throw ReaderChanged();
            connection.Boundary = chat;
            CheckBrowserSettings(connection);
        }
    }
}

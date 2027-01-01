using System.Security.Cryptography;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Web;

/// <summary>Authority and consent are supplied again on each explicitly connected turn.</summary>
public sealed record ReaderTurn(WebReader Reader, Func<IReadOnlyList<string>> CheckAuthority, ApprovalHandler ReviewSnapshot)
{
    public override string ToString() => nameof(ReaderTurn);
}

/// <summary>Only approved, inert pages survive an attached turn. No client, cookies or approval grants are retained.</summary>
public sealed class WebReader : IDisposable
{
    private readonly string _profileHome;
    private readonly byte[] _scope;
    private readonly CancellationTokenSource _disconnect = new();
    private WebTools.PublishedPages? _pages = new();

    internal object Sync { get; } = new();
    internal SemaphoreSlim Navigation { get; } = new(1, 1);
    internal CancellationToken Disconnected => _disconnect.Token;
    internal Func<HttpMessageHandler>? HandlerFactory { get; set; }
    public bool Closed { get { lock (Sync) return _pages == null; } }
    public int PageCount { get { lock (Sync) return _pages?.Count ?? 0; } }

    private WebReader(string profileHome, WebConfiguration config, IReadOnlyList<string> knownSecrets)
    {
        _profileHome = profileHome;
        _scope = Scope(config, SearchProvider.Resolve(config, []), knownSecrets);
    }

    public static async Task<WebReader> CreateAsync(string profileHome, IReadOnlyList<string>? knownSecrets = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var home = Home(profileHome);
            var config = await WebConfiguration.LoadAsync(home, token).ConfigureAwait(false);
            if (!config.Enabled || !config.BrowserEnabled)
                throw Unavailable();
            token.ThrowIfCancellationRequested();
            return new WebReader(home, config, knownSecrets ?? []);
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            throw Unavailable();
        }
    }

    private static string Home(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    // Store a comparison key, never a copy of the user's credentials or the active search provider.
    private static byte[] Scope(WebConfiguration config, SearchProvider? search, IEnumerable<string> secrets)
    {
        var keys = secrets.Where(value => !string.IsNullOrEmpty(value)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { config, search, keys }));
    }

    internal static InvalidOperationException Unavailable() =>
        new("The reader is unavailable. Check this profile’s browser settings and reconnect before trying again.");

    internal void CheckBinding(string home, WebConfiguration config, SearchProvider? search, IReadOnlyList<string> knownSecrets)
    {
        if (Closed || Home(home) != _profileHome ||
            !CryptographicOperations.FixedTimeEquals(_scope, Scope(config, search, knownSecrets)))
            throw Unavailable();
    }

    internal async Task CheckCurrentAsync(Func<IReadOnlyList<string>> checkAuthority, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Closed)
            throw Unavailable();
        var config = await WebConfiguration.LoadAsync(_profileHome, token).ConfigureAwait(false);
        var secrets = checkAuthority() ?? throw Unavailable();
        CheckBinding(_profileHome, config, SearchProvider.Resolve(config, []), secrets);
        token.ThrowIfCancellationRequested();
    }

    internal void Stage(WebTools target)
    {
        lock (Sync)
            (_pages ?? throw Unavailable()).Stage(target);
    }

    internal void Publish(WebTools source, CancellationToken token)
    {
        var updated = new WebTools.PublishedPages(source);
        lock (Sync)
        {
            token.ThrowIfCancellationRequested();
            if (_pages == null || !source.ReaderAttached)
                throw Unavailable();
            _pages = updated;
        }
    }

    internal static async Task CancelAsync(CancellationTokenSource stop)
    {
        try { await stop.CancelAsync().ConfigureAwait(false); }
        catch (Exception) { } // A failed callback cannot keep the reader connected or disclose its diagnostics.
    }

    public void Dispose()
    {
        lock (Sync)
        {
            if (_pages == null)
                return;
            _pages = null;
            HandlerFactory = null;
        }
        _ = CancelAsync(_disconnect);
    }
}

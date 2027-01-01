using Hermes.Application;

namespace Hermes.Server;

/// <summary>Explicit, profile-local lifetime for the desktop's loopback API. The caller owns the agent.</summary>
public sealed class DesktopApi : IAsyncDisposable
{
    private readonly AgentHost _host;
    private readonly DesktopApiStore _store;
    private readonly Func<string, string?> _environment;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _stop;
    private Task _completion = Task.CompletedTask;
    private Uri? _address;
    private bool _disposed;

    public DesktopApi(AgentHost host) : this(host, Environment.GetEnvironmentVariable) { }

    internal DesktopApi(AgentHost host, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _environment = environment;
        _store = new DesktopApiStore(host.Profile.Home);
    }

    public DesktopApiSettings Settings
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _store.Settings;
            }
        }
    }

    public bool IsRunning { get { lock (_gate) return _stop != null; } }
    public Uri? Address { get { lock (_gate) return _address; } }
    public Task Completion { get { lock (_gate) return _completion; } }

    public DesktopApiSettings Reload()
    {
        lock (_gate)
        {
            Editable();
            return _store.Reload();
        }
    }

    public int CountApiJobs()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _store.CountApiJobs();
    }

    /// <summary>Test one event filter and render the local JSON sample. Does not authenticate, send or store it.</summary>
    public static WebhookPreview Preview(WebhookRoute route, string json, string? eventHeader = null) =>
        WebhookRoutes.Preview(route, json, eventHeader);

    public void Validate(DesktopApiSettings settings, bool checkEnvironment = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var copy = DesktopApiStore.Copy(settings);
            _ = DesktopApiStore.Encode(copy);
            var expected = _host.Settings;
            CheckVariables(copy, expected);
            if (!checkEnvironment)
                return;
            Editable();
            using var pin = Prepare(copy, expected, out _, out _);
        }
    }

    public void Save(DesktopApiSettings settings)
    {
        lock (_gate)
        {
            Editable();
            var copy = DesktopApiStore.Copy(settings);
            CheckVariables(copy, _host.Settings);
            _store.Save(copy, DesktopApiStore.Encode(copy));
        }
    }

    public void Create(WebhookRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        lock (_gate)
        {
            var current = Settings;
            Save(current with { Routes = [.. current.Routes, route] });
        }
    }

    public void Update(WebhookRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        Edit(route.Name, _ => route);
    }

    public void SetEnabled(string name, bool enabled) => Edit(name, route => route with { Enabled = enabled });
    public void Delete(string name) => Edit(name, _ => null);

    private void Edit(string name, Func<WebhookRoute, WebhookRoute?> change)
    {
        lock (_gate)
        {
            Editable();
            var settings = Settings;
            var routes = settings.Routes.ToList();
            int index = routes.FindIndex(route => route.Name == name);
            if (index < 0)
                throw new KeyNotFoundException("The selected webhook route no longer exists.");
            if (change(routes[index]) is { } updated)
                routes[index] = updated;
            else
                routes.RemoveAt(index);
            Save(settings with { Routes = routes });
        }
    }

    private void Editable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_stop != null)
            throw new InvalidOperationException("Stop the local API before changing its settings or starting again.");
    }

    private static void CheckVariables(DesktopApiSettings settings, Preferences expected)
    {
        string?[] credentialNames = [expected.KeyVariable, expected.Subagents?.KeyVariable, expected.Speech?.KeyVariable,
            expected.Transcription?.KeyVariable, expected.Images?.KeyVariable,
            .. expected.Fallbacks?.Routes().Select(route => route.KeyVariable) ?? []];
        if (settings.Routes.Select(route => route.SecretEnv).Append(settings.KeyEnv).Any(variable =>
            credentialNames.Contains(variable, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("Use separate environment variables for providers, the API and webhook routes.");
    }

    private IDisposable Prepare(DesktopApiSettings settings, Preferences expected, out string apiKey, out WebhookRoutes? hooks)
    {
        CheckVariables(settings, expected);
        if (string.IsNullOrWhiteSpace(expected.Model))
            throw new InvalidOperationException("Choose a model before starting the local API.");
        apiKey = _environment(settings.KeyEnv) ?? "";
        var apiHash = HermesApi.KeyHash(apiKey, settings.KeyEnv);
        var reserved = new List<string> { apiKey };
        hooks = WebhookRoutes.Prepare(settings.Routes, apiHash, _environment, reserved);
        _host.ValidateModel(expected.Model);
        return _host.PinApiSettings(expected, reserved);
    }

    /// <summary>Start only the saved configuration. Cancelling the supplied lifetime token also stops the server.</summary>
    public async Task<Uri> StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task running;
        lock (_gate)
        {
            Editable();
            var lease = _store.Lease();
            IDisposable? pin = null;
            try
            {
                _store.EnsureCurrent();
                var settings = _store.Settings;
                pin = Prepare(settings, _host.Settings, out string apiKey, out var webhooks);
                var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _stop = stop;
                running = _completion = Task.Run(() =>
                    ListenAsync(settings.Port, apiKey, webhooks, lease, pin, stop, ready), CancellationToken.None);
            }
            catch
            {
                pin?.Dispose();
                lease.Dispose();
                throw;
            }
        }
        if (await Task.WhenAny(ready.Task, running).ConfigureAwait(false) == running)
        {
            await running.ConfigureAwait(false);
            throw new OperationCanceledException("The local API stopped before it was ready.", cancellationToken);
        }
        return await ready.Task.ConfigureAwait(false);
    }

    private async Task ListenAsync(int port, string apiKey, WebhookRoutes? hooks, FileStream lease, IDisposable pin,
        CancellationTokenSource stop, TaskCompletionSource<Uri> ready)
    {
        try
        {
            using (lease)
            using (pin)
            {
                await HermesApi.RunCoreAsync(_host, apiKey, port, stop.Token, preparedWebhooks: hooks,
                    started: address =>
                    {
                        lock (_gate)
                        {
                            if (stop.IsCancellationRequested)
                                return;
                            _address = address;
                            ready.TrySetResult(address);
                        }
                    }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            lock (_gate)
            {
                _address = null;
                _stop = null;
            }
            stop.Dispose();
        }
    }

    public async Task StopAsync()
    {
        Task cancellation, running;
        lock (_gate)
        {
            if (_stop == null)
                return;
            cancellation = _stop.CancelAsync();
            running = _completion;
        }
        try { await cancellation.ConfigureAwait(false); }
        finally { await running.ConfigureAwait(false); }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate) _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }
}

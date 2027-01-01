using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Hermes.LocalModels;

/// <summary>One explicitly approved model, process and endpoint. No discovery, persisted credentials or restart.</summary>
internal sealed partial class LocalServer : IAsyncDisposable
{
    private readonly LocalServerOptions _options;
    private readonly string _directory;
    private readonly int _port;
    private readonly CancellationTokenSource _ended = new();
    private readonly TaskCompletionSource _spawned = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private Process? _process;
    private string? _key;
    private bool _ready;
    private bool _stopping;

    public string BaseUrl => $"http://127.0.0.1:{_port}/v1";
    public string Model => _options.Alias;
    public Task Completion => _finished.Task;
    public bool IsRunning
    {
        get { lock (_gate) return _ready && Alive(); }
    }

    private LocalServer(LocalServerOptions options)
    {
        _options = options;
        using var reservation = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reservation.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _port = ((IPEndPoint)reservation.LocalEndPoint!).Port;
        _key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _directory = Directory.CreateTempSubdirectory("hermes-local-").FullName;
    }

    internal string GetApiKey()
    {
        lock (_gate)
            return _ready && Alive() ? _key! : throw new InvalidOperationException("The local server is unavailable.");
    }

    private bool Alive() => !_stopping && _process is { HasExited: false };

    public static async Task<LocalServer> StartAsync(LocalServerOptions options, Action<CancellationToken> recheck,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(recheck);
        if (!LocalServerSupport.IsSupported) throw new PlatformNotSupportedException(LocalServerSupport.Detail);
        if (!Path.IsPathFullyQualified(options.Executable) || !Path.IsPathFullyQualified(options.ModelPath) ||
            !options.ModelPath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Select absolute paths for the approved executable and GGUF file.");
        if (string.IsNullOrWhiteSpace(options.Alias) || options.Alias.Length > 256 ||
            options.Alias[0] == '-' || options.Alias.Any(ch => ch == ',' || char.IsControl(ch)))
            throw new ArgumentException("Select a single valid local model alias.");
        if (options.ContextLength is < 4096 or > 131072 || options.StartupTimeoutSeconds is < 1 or > 1800)
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid local context length or startup timeout.");

        var server = new LocalServer(options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.StartupTimeoutSeconds));
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token, server._ended.Token);
        bool launched = false;
        try
        {
            // Linux's parent-death signal follows the spawning thread. Keep this dedicated
            // thread alive for the lifetime of the child, even when the thread pool retires.
            var owner = new Thread(() => server.Run(recheck, startup.Token))
            {
                IsBackground = true,
                Name = "Hermes local model owner"
            };
            owner.Start();
            launched = true;
            await server._spawned.Task.ConfigureAwait(false);
            await server.VerifyAsync(startup.Token).ConfigureAwait(false);
            File.Delete(server.KeyFile);
            startup.Token.ThrowIfCancellationRequested();
            lock (server._gate)
            {
                if (!server.Alive()) throw new StartupFailure("The local model process exited during startup.");
                server._ready = true;
            }
            return server;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (launched) await server.StopAsync().ConfigureAwait(false);
            else server.CleanDirectory();
            token.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested)
                throw new TimeoutException("The local model did not become ready in time. Check available memory and the model file.");
            throw new InvalidOperationException(ex is StartupFailure ? ex.Message :
                "The local server failed to start or exited before its model could be verified.");
        }
    }

    private sealed class StartupFailure(string message) : Exception(message);

    private void Close()
    {
        Process? process;
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            _key = null;
            process = _process;
        }
        // Closing the only write end wakes the process group watchdog even on host death.
        try { process?.StandardInput.Dispose(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        _ended.Cancel();
    }

    public async Task StopAsync()
    {
        Close();
        try { await Completion.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            lock (_gate)
                if (_process is { HasExited: false } process) Kill(process);
            await Completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}

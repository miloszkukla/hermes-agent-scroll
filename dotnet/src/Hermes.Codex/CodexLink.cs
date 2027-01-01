using System.Text.Json;
using Hermes.Core;

namespace Hermes.Codex;

internal interface ICodexLink : ICodexWire, IAsyncDisposable
{
    Task Completion { get; }
    void Check();
}

internal sealed class CodexLink : ICodexLink
{
    private readonly CodexProcess _process;
    private readonly CodexWire _wire;

    private CodexLink(CodexProcess process, CodexWire wire)
    {
        _process = process;
        _wire = wire;
        Completion = Task.WhenAny(process.Completion, wire.Completion);
    }

    public Task Completion { get; }

    internal static async Task<ICodexLink?> OpenAsync(string profileHome, string executable, CodexOperation operation,
        string? model, ApprovalHandler approval, CancellationToken token)
    {
        var process = await CodexProcess.OpenAsync(profileHome, executable, operation, model, approval, token)
            .ConfigureAwait(false);
        if (process == null) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var wire = await CodexWire.ConnectAsync(process.Output, process.Input, timeout.Token).ConfigureAwait(false);
            return new CodexLink(process, wire);
        }
        catch
        {
            await process.DisposeAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The selected program did not start a compatible isolated Codex app-server.");
        }
    }

    public void Check()
    {
        if (Completion.IsCompleted || !_process.IsRunning)
            throw new InvalidOperationException("The Codex app-server connection closed. Start a new chat to continue.");
        _process.Check();
    }

    public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
    {
        Check();
        return _wire.CallAsync(method, parameters, token);
    }

    public Task<CodexNotice> ReadAsync(CancellationToken token) => _wire.ReadAsync(token);
    public bool TryRead(out CodexNotice? notice) => _wire.TryRead(out notice);

    public async ValueTask DisposeAsync()
    {
        try { await _wire.DisposeAsync().ConfigureAwait(false); }
        finally { await _process.DisposeAsync().ConfigureAwait(false); }
    }
}

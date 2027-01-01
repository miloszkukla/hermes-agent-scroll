using System.Text.Json;
using Hermes.Codex;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    internal delegate Task<ICodexLink?> OpenCodexLink(string home, string executable, CodexOperation operation,
        string? model, ApprovalHandler approval, CancellationToken token);

    internal OpenCodexLink OpenCodex { get; init; } = CodexLink.OpenAsync;
    private readonly CancellationTokenSource _codexLifetime = new();
    private CodexChat? _codexChat;
    private bool _openingCodex;

    public async Task<CodexStatus?> CodexAccountAsync(string executable, CodexOperation operation, ApprovalHandler approval,
        Func<CodexDeviceCode, CancellationToken, Task>? display = null, CancellationToken token = default)
    {
        if (operation is not (CodexOperation.Status or CodexOperation.Login or CodexOperation.Logout) ||
            (operation == CodexOperation.Login) != (display != null))
            throw new ArgumentException("Choose status, device sign-in with a code display, or sign out.");
        using var lifetime = BeginCodex(executable, operation, approval, token);
        var ct = lifetime.Token;
        try
        {
            await using var link = await LaunchCodexAsync(executable, operation, null, approval, ct).ConfigureAwait(false);
            if (link == null) return null;
            lifetime.CancelAfter(operation == CodexOperation.Login ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(30));
            var wire = new CheckedCodexWire(link, (_, token) => CheckCodexAccess(operation, token));
            bool signedIn;
            if (operation == CodexOperation.Login)
            {
                await CodexAccount.LoginAsync(wire, async (code, pending) =>
                {
                    CheckCodexAccess(operation, ct);
                    link.Check();
                    await display!(code, pending).WaitAsync(pending).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                signedIn = true;
            }
            else if (operation == CodexOperation.Logout)
            {
                await CodexAccount.LogoutAsync(wire, ct).ConfigureAwait(false);
                signedIn = false;
            }
            else signedIn = await CodexAccount.ReadAsync(wire, ct).ConfigureAwait(false) != null;
            ct.ThrowIfCancellationRequested();
            link.Check();
            return new CodexStatus(signedIn);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !_codexLifetime.IsCancellationRequested)
        {
            throw new InvalidOperationException("The Codex account action timed out. Check account status before retrying.");
        }
        finally { lock (_settingsLock) _openingCodex = false; }
    }

    public bool ValidCodexModel(string? model) =>
        !string.IsNullOrEmpty(model) && model.Length <= 128 && char.IsAsciiLetterOrDigit(model[0]) &&
        model.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') &&
        !model.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) && RedactCredentials(model) == model;

    public async Task<ICodexChat?> StartCodexAsync(string executable, string model, ApprovalHandler approval,
        CancellationToken token = default)
    {
        if (!ValidCodexModel(model))
            throw new ArgumentException("Enter a non-sensitive Codex model ID of up to 128 letters, digits, periods, hyphens or underscores.");
        using var lifetime = BeginCodex(executable, CodexOperation.Chat, approval, token);
        var ct = lifetime.Token;
        ICodexLink? link = null;
        FileStream? claim = null;
        try
        {
            link = await LaunchCodexAsync(executable, CodexOperation.Chat, model, approval, ct).ConfigureAwait(false);
            if (link == null) return null;
            lifetime.CancelAfter(TimeSpan.FromSeconds(60));
            var wire = new CheckedCodexWire(link, (_, token) => CheckCodexAccess(CodexOperation.Chat, token));
            var identity = await CodexAccount.ReadAsync(wire, ct).ConfigureAwait(false)
                ?? throw CodexAccessException.SignedOut();
            var thread = await CodexThread.StartAsync(wire, model, ct).ConfigureAwait(false);
            if (await CodexAccount.ReadAsync(wire, ct).ConfigureAwait(false) != identity) throw ChangedCodex();
            lock (_settingsLock)
            {
                CheckCodexAccess(CodexOperation.Chat, ct);
                link.Check();
                var route = new SessionRoute(Guid.NewGuid().ToString("N"), SessionStore.CodexOrigin);
                var session = Store.CreateBound(null, null, model, route);
                claim = Claim(session.Id);
                var initial = Store.ReadLiveBoundary(session.Id);
                if (initial is not { LastSequence: 0, Queued: false, Automatic: false, Workspace: null } ||
                    initial.Route != route || initial.Model != model) throw ChangedCodex();
                var chat = new CodexChat(this, link, claim, wire, identity, thread, initial);
                _codexChat = chat;
                link = null;
                claim = null;
                chat.Observe();
                return chat;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !_codexLifetime.IsCancellationRequested)
        {
            throw new InvalidOperationException("The Codex chat did not start in time. No message was sent.");
        }
        finally
        {
            try
            {
                claim?.Dispose();
                if (link != null) await link.DisposeAsync().ConfigureAwait(false);
            }
            finally { lock (_settingsLock) _openingCodex = false; }
        }
    }

    private CancellationTokenSource BeginCodex(string executable, CodexOperation operation, ApprovalHandler approval, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        if (!Path.IsPathFullyQualified(executable) || RedactCredentials(executable) != executable ||
            WorkspaceReferences.HasHiddenControls(executable) || executable.Any(char.IsControl))
            throw new ArgumentException("Select an absolute path to the trusted Codex executable without credentials or control characters.");
        CheckCodexAccess(operation, token);
        lock (_settingsLock)
        {
            if (_openingCodex || _codexChat != null)
                throw new InvalidOperationException("Finish the current Codex action or end its chat first.");
            _codexLifetime.Token.ThrowIfCancellationRequested();
            _openingCodex = true;
            return CancellationTokenSource.CreateLinkedTokenSource(_codexLifetime.Token, token);
        }
    }

    private async Task<ICodexLink?> LaunchCodexAsync(string executable, CodexOperation operation, string? model,
        ApprovalHandler approval, CancellationToken token)
    {
        var offered = 0;
        async Task<bool> Review(ApprovalRequest request, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref offered, 1) != 0 || request.ToolName != "codex_start" ||
                RedactCredentials(request.Details) != request.Details || RedactCredentials(request.Description) != request.Description)
                throw new InvalidOperationException("The Codex launch review is unavailable or contains sensitive information.");
            CheckCodexAccess(operation, token);
            bool granted = await approval(request, ct).WaitAsync(ct).ConfigureAwait(false);
            CheckCodexAccess(operation, token);
            return granted;
        }
        return await OpenCodex(Profile.Home, executable, operation, model, Review, token).ConfigureAwait(false);
    }

    private void CheckCodexAccess(CodexOperation operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _codexLifetime.Token.ThrowIfCancellationRequested();
        if (operation is CodexOperation.Chat or CodexOperation.Login) Pause.EnsureRunning();
    }

    private void CloseCodex()
    {
        _codexLifetime.Cancel();
        CodexChat? chat;
        lock (_settingsLock) chat = _codexChat;
        chat?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static InvalidOperationException ChangedCodex() => new(
        "The Codex account, thread or local conversation changed. Inspect the saved chat and start a fresh thread.");

    // Recheck the live host and the session immediately before each irreversible request.
    private sealed class CheckedCodexWire(ICodexLink link, Action<string, CancellationToken> check) : ICodexWire
    {
        internal Action<string, CancellationToken> Check { get; set; } = check;

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (method is not ("turn/interrupt" or "account/login/cancel")) Check(method, token);
            return link.CallAsync(method, parameters, token);
        }

        public Task<CodexNotice> ReadAsync(CancellationToken token) => link.ReadAsync(token);
        public bool TryRead(out CodexNotice? notice) => link.TryRead(out notice);
    }
}

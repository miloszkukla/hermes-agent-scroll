using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Hermes.Core;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Codex;

/// <summary>One reviewed, profile-exclusive, sandboxed app-server. No general purpose process launcher.</summary>
internal sealed partial class CodexProcess : IAsyncDisposable
{
    private readonly State _state;
    private readonly Image _image;
    private readonly object _gate = new();
    private readonly AnonymousPipeServerStream _input = new(PipeDirection.Out, HandleInheritability.None);
    private readonly AnonymousPipeServerStream _output = new(PipeDirection.In, HandleInheritability.None);
    private readonly AnonymousPipeServerStream _status = new(PipeDirection.In, HandleInheritability.None);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SafeFileHandle? _process;
    private Task? _watcher, _closing;

    private CodexProcess(State state, Image image)
    {
        _state = state;
        _image = image;
    }

    internal Stream Output => _output;
    internal Stream Input => _input;
    internal Task Completion => _completion.Task;
    internal bool IsRunning
    {
        get { lock (_gate) return _closing == null && _process is { IsClosed: false } && !Completion.IsCompleted; }
    }

    internal static Task<CodexProcess?> OpenAsync(string profileHome, string executable, CodexOperation operation,
        string? model, ApprovalHandler approval, CancellationToken token, bool allowNetwork = true)
    {
        ArgumentNullException.ThrowIfNull(approval);
        token.ThrowIfCancellationRequested();
        Validate(profileHome, executable, operation, model);
        return Task.Run(async () =>
        {
            State? state = null;
            Image? image = null;
            CodexProcess? process = null;
            try
            {
                RequireSandbox();
                state = new State(profileHome);
                image = new Image(executable, token);
                var review = Review(profileHome, operation, model, image, state, allowNetwork);
                token.ThrowIfCancellationRequested();
                bool approved;
                try { approved = await approval(review, token).WaitAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception) { throw new InvalidOperationException("The Codex startup review did not complete."); }
                token.ThrowIfCancellationRequested();
                if (!approved) return null;
                using var frozen = image.Freeze(token);
                process = new CodexProcess(state, image);
                state = null;
                image = null;
                await process.StartAsync(frozen, allowNetwork, token).ConfigureAwait(false);
                await process.CheckNamespaceAsync(allowNetwork).WaitAsync(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                process.Check();
                token.ThrowIfCancellationRequested();
                var ready = process;
                process = null;
                return ready;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (InvalidOperationException) when (process == null) { throw; }
            catch (PlatformNotSupportedException) { throw; }
            catch (InvalidDataException) when (process == null) { throw; }
            catch (Exception)
            {
                // Raw host paths, native error text and server diagnostics never escape.
                if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                throw StartFailed();
            }
            finally
            {
                if (process != null) await process.DisposeAsync().ConfigureAwait(false);
                state?.Dispose();
                image?.Dispose();
            }
        }, token);
    }

    private static void Validate(string home, string path, CodexOperation operation, string? model)
    {
        static bool Safe(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 4096 &&
            !value.EnumerateRunes().Any(r => r == Rune.ReplacementChar || Rune.GetUnicodeCategory(r) is
                UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
        if (!Safe(home) || !Safe(path) || !Path.IsPathFullyQualified(home) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Choose absolute local profile and executable paths that can be displayed safely.");
        if (path.StartsWith(Path.Join(home, "codex-app-server") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Choose a Codex executable outside its private account state.");
        if (!Enum.IsDefined(operation) || (operation == CodexOperation.Chat
            ? model is not { Length: > 0 and <= 128 } || !char.IsAsciiLetterOrDigit(model[0]) ||
              model.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
              model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))
            : model != null))
            throw new ArgumentException("Choose an explicit Codex operation, with a model ID only for a new chat.");
    }

    private static ApprovalRequest Review(string home, CodexOperation operation, string? model, Image image,
        State state, bool allowNetwork)
    {
        string warning = allowNetwork
            ? "The executable can use the network, including local services, and access this profile’s isolated Codex account."
            : "This check has no network access. The executable can access this profile’s isolated Codex account.";
        string action = operation switch
        {
            CodexOperation.Login => "Approve only if you intend to sign in using a separate device code.",
            CodexOperation.Logout => "This signs out the isolated account in this profile.",
            CodexOperation.Chat => "New text messages go to the selected account. Account limits and charges may apply.",
            _ => "This checks whether the isolated account is signed in."
        };
        string details = $"Operation   {operation}\nProfile   {Path.GetFileName(home)}\n" +
            (model == null ? "" : $"Model   {model}\n") +
            $"Executable   {image.PathName}\nSHA-256   {image.Digest}\nPrivate state   {state.PathName}\n\n" +
            $"{warning}\n{action}\n\n" +
            "Run only a trusted static Codex binary. The app-server owns its private file credentials. " +
            "Hermes supplies an empty working directory and no existing CLI account, workspace or tools.";
        if (Encoding.UTF8.GetByteCount(details) > 16 * 1024)
            throw new ArgumentException("Use shorter paths so the complete launch can be reviewed.");
        return new("codex_start", "Start an isolated Codex app-server for this operation?", details);
    }

    internal void Check()
    {
        lock (_gate)
        {
            if (!IsRunning) throw new IOException("The isolated Codex app-server is no longer available.");
            try
            {
                _state.Check();
                _image.Check();
                if (Linux.Signal(_process!, 0, IntPtr.Zero, 0) != 0) throw StateChanged();
            }
            catch
            {
                Kill();
                throw StateChanged();
            }
        }
    }

    private void Reap(int pid)
    {
        while (Linux.Wait(pid, out _, 0) < 0 && Marshal.GetLastPInvokeError() == 4) { }
        lock (_gate) _process?.Dispose();
        _state.WaitForSandbox();
    }

    private void Watch(int pid)
    {
        try { Reap(pid); }
        finally { Release(); }
    }

    private void Release()
    {
        lock (_gate)
        {
            _process?.Dispose();
            _image.Dispose();
            _state.Dispose();
            _completion.TrySetResult();
        }
    }

    private void Kill()
    {
        lock (_gate)
        {
            if (_process is { IsClosed: false } held) Linux.Signal(held, 9, IntPtr.Zero, 0);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_closing ??= ShutdownAsync());
    }

    private async Task ShutdownAsync()
    {
        _input.Dispose();
        if (_watcher == null) Release();
        try
        {
            if (await Task.WhenAny(Completion, Task.Delay(1000)).ConfigureAwait(false) != Completion)
            {
                Kill();
                // Do not release a live process's state if the kernel delays exit.
                await Task.WhenAny(Completion, Task.Delay(3000)).ConfigureAwait(false);
            }
        }
        finally
        {
            _output.Dispose();
            _status.Dispose();
        }
    }
}

using System.Text.RegularExpressions;
using Hermes.Application;
using Hermes.Codex;
using Hermes.Core;

namespace Hermes.Cli.Tests;

internal sealed class CodexTerminalFixture : StringWriter, ICodexTerminalFixture, ICodexChat
{
    internal static readonly string Executable = Path.Combine(Path.GetTempPath(), "synthetic path", "codex-fixture");
    internal const string ModelId = "synthetic_1.2";
    internal const string Failure = "private-upstream-error-do-not-print";
    internal const string VerificationUrl = "https://auth.openai.com/codex/device";
    private const string OpenScreen = "\u001b[?1049h";
    private const string CloseScreen = "\u001b[?1049l";
    private readonly Queue<ConsoleKeyInfo> _batch = new();
    private readonly Queue<string> _lines = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _challenge;
    private bool _visible;
    internal int Reviews { get; private set; }
    internal int Accepted { get; private set; }
    internal int Starts { get; private set; }
    internal int Released { get; private set; }
    internal int DeviceScreens { get; private set; }
    internal bool Cleared { get; private set; } = true;
    internal bool Fallback { get; private set; }
    internal bool ApprovalVisible { get; private set; }
    internal bool CodeVisible { get; private set; }
    internal bool Interrupted { get; private set; }
    internal List<string> Sent { get; } = [];
    internal string? Answer { get; set; }
    internal string? InvalidUrl { get; set; }
    internal string? InvalidCode { get; set; }
    internal string? DuringReply { get; set; }
    internal bool Fail { get; set; }
    internal bool DuplicateDisplay { get; set; }
    internal bool CloseOnIdle { get; set; }
    internal bool SkipReview { get; set; }
    internal bool UnsafeReview { get; set; }
    internal bool LoseForegroundOnDisplay { get; set; }
    internal bool LoseForegroundOnDecision { get; set; }
    internal Func<CodexDeviceCode, CancellationToken, Task>? SavedDisplay { get; private set; }
    internal ApprovalHandler? SavedReview { get; private set; }
    internal CancellationTokenSource? CancelOnDisplay { get; set; }
    internal Func<ChatMessage>? Response { get; set; }
    public bool Foreground { get; set; } = true;
    public string SessionId => "synthetic-session";
    public string Model { get; set; } = ModelId;
    public Task Completion => _completion.Task;
    public bool IsRunning => !Completion.IsCompleted;

    public override void Write(string? value)
    {
        if (value?.Contains(OpenScreen, StringComparison.Ordinal) == true)
        {
            _visible = true;
            Cleared = false;
        }
        if (value?.Contains(CloseScreen, StringComparison.Ordinal) == true)
        {
            _visible = false;
            Cleared = value.Contains("\u001b[2J", StringComparison.Ordinal);
        }
        if (!_visible) base.Write(value);
    }

    public override void Write(System.Text.StringBuilder? value)
    {
        if (!_visible) base.Write(value);
    }

    public override void WriteLine(string? value)
    {
        if (value?.StartsWith("Type CODEX ", StringComparison.Ordinal) == true)
        {
            Reviews++;
            ApprovalVisible = _visible;
            _challenge = Regex.Match(value, @"Type (CODEX [A-F0-9]{6}) to allow once").Groups[1].Value;
        }
        if (value?.Contains(VerificationUrl, StringComparison.Ordinal) == true)
        {
            DeviceScreens++;
            CodeVisible = _visible;
        }
        if (!_visible) base.WriteLine(value);
    }

    internal void Buffer(string input)
    {
        foreach (char c in input)
            _batch.Enqueue(new(c, c switch
            {
                '\r' => ConsoleKey.Enter, '\u001b' => ConsoleKey.Escape, '\u0003' => ConsoleKey.C, _ => 0
            }, false, false, c == '\u0003'));
    }

    private ConsoleKeyInfo Read()
    {
        if (_batch.Count == 0)
        {
            if (_challenge is { } current)
            {
                if (LoseForegroundOnDecision) Foreground = false;
                string answer = Answer == "paste" ? "\u001b[200~" + current + "\u001b[201~" : Answer ?? current;
                _challenge = null;
                Buffer(answer + "\r");
            }
            else if (_lines.TryDequeue(out var line)) Buffer(line + "\r");
            else Buffer("\u0003");
        }
        return _batch.Dequeue();
    }

    internal async Task<CliResult> RunAsync(string[] args, string[]? lines = null, bool attended = true,
        CancellationToken token = default)
    {
        foreach (string line in lines ?? []) _lines.Enqueue(line);
        using var output = new StringWriter();
        using var empty = new StringReader("");
        using var session = new CliFixture();
        var app = new CliApplication(empty, output, this, attended,
            _ => { Fallback = true; throw new InvalidOperationException(); })
        {
            InputKeys = new(Read, () => _batch.Count > 0),
            CodexFixture = this
        };
        int code = await app.RunAsync(["--home", session.Root, "codex", .. args], token)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        return new(code, output.ToString(), ToString());
    }

    internal Task<CliResult> ActionAsync(string action, string[]? lines = null, bool attended = true) =>
        RunAsync(action == "chat" ? ["chat", "--executable", Executable, "--model", ModelId] :
            [action, "--executable", Executable], lines, attended, TestContext.Current.CancellationToken);

    internal static ApprovalRequest Request => new("codex_start", "Review this isolated operation?", "Synthetic app-server review.");
    internal static CodexDeviceCode Code => new(VerificationUrl, "TEST-0000");

    private async Task<bool> ApproveAsync(string executable, ApprovalHandler approval, CancellationToken token)
    {
        Starts++;
        if (executable != Executable) throw new InvalidOperationException();
        SavedReview = approval;
        if (SkipReview) return true;
        var request = UnsafeReview ? Request with { Details = "\u001b[2J" + Failure } : Request;
        if (!await approval(request, token)) return false;
        Accepted++;
        return true;
    }

    public async Task<CodexStatus?> AccountAsync(string executable, CodexOperation operation, ApprovalHandler approval,
        Func<CodexDeviceCode, CancellationToken, Task>? display, CancellationToken token)
    {
        SavedDisplay = display;
        if (!await ApproveAsync(executable, approval, token)) return null;
        if (operation == CodexOperation.Login)
        {
            if (display == null) throw new InvalidOperationException();
            await display(new(InvalidUrl ?? VerificationUrl, InvalidCode ?? Code.UserCode), token);
            if (DuplicateDisplay) await display(Code, token);
            if (LoseForegroundOnDisplay)
            {
                Foreground = false;
                await Task.Delay(Timeout.Infinite, token);
            }
            CancelOnDisplay?.Cancel();
            token.ThrowIfCancellationRequested();
        }
        if (Fail) throw new InvalidOperationException(Failure);
        return new(operation != CodexOperation.Logout);
    }

    public async Task<ICodexChat?> StartAsync(string executable, string model, ApprovalHandler approval, CancellationToken token)
    {
        if (model != ModelId) throw new InvalidOperationException();
        if (!await ApproveAsync(executable, approval, token)) return null;
        if (CloseOnIdle) _completion.TrySetResult();
        return this;
    }

    public async Task<ChatMessage> SendAsync(string text, TurnCallbacks? callbacks = null, CancellationToken token = default)
    {
        if (callbacks != null) throw new InvalidOperationException();
        Sent.Add(text);
        if (DuringReply != null)
        {
            Buffer(DuringReply);
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { Interrupted = true; throw; }
        }
        if (Fail) throw new InvalidOperationException(Failure);
        return Response?.Invoke() ?? new("assistant", $"Answer {Sent.Count}", Reasoning: Failure);
    }

    public override ValueTask DisposeAsync()
    {
        Released++;
        _completion.TrySetResult();
        return ValueTask.CompletedTask;
    }
}

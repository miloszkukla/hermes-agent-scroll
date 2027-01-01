using Hermes.Application;
using Hermes.Codex;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Cli;

// Synthetic operators are available to tests with private streams only.
internal interface ICodexTerminalFixture
{
    bool Foreground { get; }
    Task<CodexStatus?> AccountAsync(string executable, CodexOperation operation, ApprovalHandler approval,
        Func<CodexDeviceCode, CancellationToken, Task>? display, CancellationToken token);
    Task<ICodexChat?> StartAsync(string executable, string model, ApprovalHandler approval, CancellationToken token);
}

public sealed partial class CliApplication
{
    internal ICodexTerminalFixture? CodexFixture { get; init; }

    private async Task<int> CodexAsync(CancellationToken token)
    {
        const string usage = "Use codex status, login or logout with --executable PATH, or codex chat --executable PATH --model ID.";
        var operation = _args.Action switch
        {
            "status" => CodexOperation.Status,
            "login" => CodexOperation.Login,
            "logout" => CodexOperation.Logout,
            "chat" => CodexOperation.Chat,
            _ => throw new ArgumentException(usage)
        };
        bool chat = operation == CodexOperation.Chat;
        string? executable = _args.Get("executable");
        string? model = _args.Get("model");
        if (_args.At(2) != null || _args.Keys.Any(key => key is not ("home" or "profile" or "executable" or "model")) ||
            chat != (model != null) ||
            string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) ||
            executable.Length > 4096 || executable.Split(['/', '\\']).Contains("..") ||
            executable.Any(char.IsControl) || WorkspaceReferences.HasHiddenControls(executable) ||
            SecretRedactor.Redact(executable) != executable)
            throw new ArgumentException(usage);

        token.ThrowIfCancellationRequested();
        var fixture = CodexFixture;
        bool realConsole = ReferenceEquals(input, Console.In) && ReferenceEquals(output, Console.Out) &&
            ReferenceEquals(diagnostics, Console.Error);
        if (!LocalTerminal || (fixture == null
                ? !realConsole || InputKeys != null || !CodexScreen.Attended
                : InputKeys == null || ReferenceEquals(input, Console.In) || ReferenceEquals(output, Console.Out) ||
                    ReferenceEquals(diagnostics, Console.Error) || !fixture.Foreground))
            throw new ArgumentException("Use an attended Linux foreground terminal with input, output and diagnostics attached.");

        var keys = InputKeys ?? new TerminalPaste(() => Console.ReadKey(intercept: true), () => Console.KeyAvailable);
        var editor = _editor = new TerminalEditor(diagnostics, [], keys);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var screen = new CodexScreen(diagnostics, editor, fixture, operation, lifetime.Token);
        var guard = screen.WatchAsync(lifetime);
        try
        {
            screen.Check();
            using var host = new AgentHost(new Profile(_args.Get("home"), _args.Get("profile") ?? "default"), createProvider);
            if (chat && !host.ValidCodexModel(model))
            {
                diagnostics.WriteLine("Choose a non-sensitive Codex model ID of up to 128 letters, digits, periods, hyphens or underscores.");
                return 2;
            }
            editor.EnableBracketedPaste();
            if (chat)
            {
                await using var thread = fixture == null
                    ? await host.StartCodexAsync(executable, model!, screen.ReviewAsync, lifetime.Token)
                    : await fixture.StartAsync(executable, model!, screen.ReviewAsync, lifetime.Token);
                if (!screen.Finish(thread != null)) return 0;
                if (thread!.Model != model) throw new InvalidOperationException();
                return await CodexChatAsync(thread, editor, keys, screen, lifetime.Token);
            }

            Func<CodexDeviceCode, CancellationToken, Task>? display =
                operation == CodexOperation.Login ? screen.DisplayAsync : null;
            var status = fixture == null
                ? await host.CodexAccountAsync(executable, operation, screen.ReviewAsync, display, lifetime.Token)
                : await fixture.AccountAsync(executable, operation, screen.ReviewAsync, display, lifetime.Token);
            if (!screen.Finish(status != null)) return 0;
            if (operation == CodexOperation.Login && !status!.SignedIn || operation == CodexOperation.Logout && status!.SignedIn)
                throw new InvalidOperationException();
            output.WriteLine(status!.SignedIn ? "Codex is signed in for this profile." : "Codex is signed out for this profile.");
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            screen.Dispose();
            if (token.IsCancellationRequested) return 130;
            diagnostics.WriteLine(ex is CodexAccessException hint ? "Codex did not complete. " + hint.Message :
                "Codex did not complete. Check the trusted executable, profile, account and foreground terminal. No automatic retry.");
            return 1;
        }
        finally
        {
            await lifetime.CancelAsync();
            await guard;
        }
    }
}

using Hermes.Application;

namespace Hermes.Cli;

// Synthetic operators may only be used with private test streams and a synthetic keyboard.
internal interface ITerminalMcpFixture : ITerminalReviewFixture
{
    Task<McpManager> OpenAsync(string? sessionId, string? workspace, Func<bool> current, CancellationToken token);
}

public sealed partial class CliApplication
{
    internal ITerminalMcpFixture? McpFixture { get; init; }

    private async Task<bool> ManageTerminalMcpAsync(Conversation chat, CancellationToken token)
    {
        var fixture = McpFixture;
        var editor = _editor;
        var host = _host;
        var session = chat.Session?.Id;
        string? workspace = chat.Workspace;
        bool realConsole = ReferenceEquals(input, Console.In) && ReferenceEquals(output, Console.Out) &&
            ReferenceEquals(diagnostics, Console.Error);
        if (editor == null || host.Settings.Access != AccessMode.Ask || _args.At(1) != null ||
            _args.Keys.Any(key => key is "oneshot" or "query" or "query-file" or "gateway" or "portal" or "yes") ||
            (fixture == null ? !realConsole || InputKeys != null :
                InputKeys == null || ReferenceEquals(input, Console.In) || ReferenceEquals(output, Console.Out) ||
                    ReferenceEquals(diagnostics, Console.Error)))
            throw new InvalidOperationException(ToolControlCommand.Hint);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = lifetime.Token;

        // The manager owns the session claim. Do not query or reacquire it from this predicate.
        bool Current() => !ct.IsCancellationRequested && ReferenceEquals(_host, host) && ReferenceEquals(_editor, editor) &&
            PrivateWriteTerminal && !editor.Recalled && !editor.HasDraft && chat.Session?.Id == session && chat.Workspace == workspace &&
            chat.Live == null && chat.Browser == null && chat.Rewind == null && chat.Mixture == null && chat.Permit == null &&
            chat.Held == null && chat.ReferenceDraft == null && chat.SendingBusyDraft == null && chat.Files.Count == 0 &&
            string.IsNullOrEmpty(chat.Skill) && (session == null || !chat.Parked.ContainsKey(session) && !chat.BusyDrafts.ContainsKey(session)) &&
            chat.Questions.Pending == null && !chat.Questions.Jobs.Rows.Any(job => !job.Result.IsCompleted) &&
            (fixture?.Foreground ?? TerminalReviewScreen.Attended);

        if (!Current()) throw new InvalidOperationException(ToolControlCommand.Hint);
        var keys = editor.ReviewKeys;
        var screen = new TerminalMcpScreen(diagnostics, keys, fixture, ct);
        var watcher = screen.WatchAsync(lifetime, Current);
        bool resume = false;
        try
        {
            keys.Reviewing = true;
            editor.DiscardTypeahead();
            using var manager = fixture == null
                ? await host.OpenMcpManagerAsync(session, workspace, Current, ct)
                : await fixture.OpenAsync(session, workspace, Current, ct);
            if (!Current() || manager.ProfileName != host.Profile.Name) throw new InvalidOperationException();
            var picker = new TerminalMcpPicker(manager, screen, Current, host.RedactCredentials, ct);
            string result = await picker.RunAsync();
            if (!Current()) throw new InvalidOperationException();
            output.WriteLine(result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (McpPolicyFile.RecoveryNeeded ex)
        {
            diagnostics.WriteLine(ex.Message);
        }
        catch (TerminalMcpInputException)
        {
            diagnostics.WriteLine("Choose the listed numbers once each. No policy change was requested.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Diagnostics may contain a server response, command, credential or endpoint.
            diagnostics.WriteLine("MCP management stopped. Check the profile, server and chat state, then reopen /mcp manage.");
        }
        finally
        {
            await lifetime.CancelAsync();
            await watcher;
            try
            {
                if (fixture?.Foreground ?? TerminalReviewScreen.Attended)
                {
                    editor.DiscardTypeahead();
                    resume = true;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            finally { keys.Reviewing = false; }
        }
        // Never allow residual approval keys to become a subsequent message.
        if (!resume) diagnostics.WriteLine("Ending chat input because the foreground terminal is unavailable.");
        return resume;
    }
}

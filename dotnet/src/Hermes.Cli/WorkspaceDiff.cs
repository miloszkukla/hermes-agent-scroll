using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task WorkspaceDiffAsync(string? sessionId, string? workspace, string? arguments, CancellationToken token)
    {
        if (!CanAsk || ReferenceEquals(output, Console.Out) && Console.IsOutputRedirected ||
            ReferenceEquals(diagnostics, Console.Error) && Console.IsErrorRedirected)
            throw new InvalidOperationException("Review project changes in an interactive terminal with private output.");
        var request = WorkspaceDiff.Parse(arguments);
        var text = await _host.WorkspaceDiffAsync(sessionId, workspace, request, token,
            (permission, ct) => permission.ToolName == "inspect_worktree" && CanReviewLocalInput && LocalTerminal &&
                _editor?.RestoredSteering != true ? ApproveTerminalSelectionAsync(permission, ct) : Task.FromResult(false))
            .ConfigureAwait(false);
        output.WriteLine(Clean(text));
    }
}

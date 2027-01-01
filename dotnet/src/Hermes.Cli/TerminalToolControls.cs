using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task<bool> TerminalToolControlsAsync(Conversation chat, string line, CancellationToken token)
    {
        var host = _host;
        var id = chat.Session?.Id;
        var workspace = chat.Workspace;
        var command = ToolControlCommand.Parse(line);
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (!PrivateWriteTerminal || _args.Json || _args.StreamJson || ReferenceEquals(input, Console.In) && _editor == null ||
                chat.Session?.Id != id || _host != host || chat.Workspace != workspace || chat.Live != null ||
                chat.Mixture != null || chat.Rewind != null || chat.Permit != null ||
                command.ChangesPolicy && (_args.Has("yes") || chat.ReferenceDraft != null || chat.Held != null ||
                    !string.IsNullOrEmpty(chat.Skill)))
                throw new InvalidOperationException(ToolControlCommand.Hint);
        }

        async Task<bool> Review(ApprovalRequest request, CancellationToken ct)
        {
            Check();
            PrintTerminalPreview(request.Details);
            DiscardTerminalInput(ct);
            var accepted = await ConfirmOnceAsync(request.Description, ct);
            Check();
            return accepted;
        }

        Check();
        if (command.Kind == ToolControlKind.ManageMcp)
            return await ManageTerminalMcpAsync(chat, token);
        var report = await host.ReviewToolControlsAsync(command, id, workspace, Review, token: token);
        output.WriteLine(Clean(report.Title + "\n" + report.Body));
        return true;
    }
}

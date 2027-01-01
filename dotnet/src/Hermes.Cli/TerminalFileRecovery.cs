using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task TerminalFileRecoveryAsync(Conversation chat, string text, CancellationToken token)
    {
        if (!FileRecoveryCommand.TryParse(text, out var command)) throw new ArgumentException(FileRecoveryCommand.Usage);
        var host = _host;
        var id = chat.Session?.Id ?? throw new InvalidOperationException("Resume the private chat that made the edit first.");
        var workspace = chat.Workspace;
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (!PrivateWriteTerminal || _args.Json || _args.StreamJson || _args.Has("yes") ||
                ReferenceEquals(input, Console.In) && _editor == null ||
                chat.Session?.Id != id || _host != host || chat.Workspace != workspace || chat.Live != null ||
                chat.Mixture != null || chat.Rewind != null || chat.Permit != null ||
                chat.ReferenceDraft != null || chat.Held != null || !string.IsNullOrEmpty(chat.Skill))
                throw new InvalidOperationException(FileRecoveryCommand.Hint);
        }

        async Task<bool> Review(ApprovalRequest request, CancellationToken ct)
        {
            Check();
            PrintTerminalPreview(request.Details);
            DiscardTerminalInput(ct);
            bool accepted = await ConfirmOnceAsync(request.Description, ct);
            Check();
            return accepted;
        }

        Check();
        switch (command.Action)
        {
            case FileRecoveryAction.Retain:
                var retained = await host.RetainVersionAsync(id, command.Id, command.Path, Review, token);
                output.WriteLine(retained == null ? "Retention declined. Nothing was saved." : $"Retained version {retained.Id}");
                break;
            case FileRecoveryAction.List:
                var versions = host.RetainedVersions(id);
                if (versions.Count == 0) output.WriteLine("No retained file versions in this chat.");
                foreach (var item in versions)
                    output.WriteLine(Clean($"{item.Id}  {item.RetainedAt:u}  {item.Path}  ({item.Bytes:N0} bytes)"));
                break;
            case FileRecoveryAction.Compare:
                var comparison = await host.CompareRetainedAsync(id, command.Id, token);
                Check();
                var delta = comparison.AfterAvailable ? comparison.Diff : "The current file is unavailable for comparison.";
                PrintTerminalPreview($"Retained version {command.Id}   {comparison.Change.Path}\n\n" +
                    $"Retained text\n{comparison.BeforeText}\n\nChanges from retained text to current file\n{delta}");
                break;
            case FileRecoveryAction.Save:
                var saved = await host.SaveRetainedAsync(id, command.Id, command.Path, Review, token);
                output.WriteLine(Clean(saved.Content));
                break;
            case FileRecoveryAction.Forget:
                var removed = await host.ForgetRetainedAsync(id, command.Id, Review, token);
                output.WriteLine(Clean(removed.Content));
                break;
        }
    }
}

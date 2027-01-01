using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task StageImageAsync(Conversation chat, string command, CancellationToken token)
    {
        var id = chat.Session?.Id;
        var workspace = chat.Workspace;
        var files = chat.Files.ToArray();
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (!PrivateWriteTerminal || _args.Has("yes") || _editor == null && ReferenceEquals(input, Console.In) ||
                !chat.SelectedWorkspace || chat.Session?.Id != id || chat.Workspace != workspace ||
                chat.Permit != null || chat.Held != null || chat.ReferenceDraft != null || chat.Rewind != null ||
                chat.Live != null || chat.Mixture != null || !chat.Files.SequenceEqual(files))
                throw new InvalidOperationException(ImageCommand.Hint);
        }

        Check();
        if (files.Length >= Attachments.Limit) throw new InvalidOperationException("Attachment limit reached.");
        var image = await _host.ReadWorkspaceImageAsync(id, command, workspace, token);
        Check();
        chat.Files.Add(image.File);
        diagnostics.WriteLine(Clean($"Staged image • {image.Description} • {chat.Files.Count} attached."));
        diagnostics.WriteLine("Type a message to send. /detach removes all staged files.");
    }
}

using System.Globalization;
using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    internal TerminalClipboard? Clipboard { get; init; }

    private const string ClipboardRefusal = "Use /copy or /paste at an idle, attended private terminal on this computer.";
    private const string ClipboardUsage = "Use /copy [NUMBER] for an assistant reply, or /paste for a clipboard image.";

    private async Task ClipboardCommandAsync(Conversation chat, string command, string action, string argument,
        CancellationToken token)
    {
        if (!PrivateWriteTerminal || _args.Has("yes") || _editor == null && Clipboard == null ||
            chat.Permit != null || chat.Held != null || chat.ReferenceDraft != null || chat.Rewind != null ||
            chat.Live != null || chat.Mixture != null)
            throw new InvalidOperationException(ClipboardRefusal);
        token.ThrowIfCancellationRequested();
        if (command.Any(char.IsControl)) throw new ArgumentException(ClipboardUsage);

        var id = chat.Session?.Id;
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (chat.Session?.Id != id || id != null && (_host.ChatInUse(id) ||
                _host.Store.Get(id) is not { ApiManaged: false, Archived: false }))
                throw new InvalidOperationException(ClipboardRefusal);
        }

        var clipboard = Clipboard ?? new TerminalClipboard();
        if (action == "/copy")
        {
            int? number = null;
            if (argument.Length != 0)
            {
                if (!int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index < 1)
                    throw new ArgumentException(ClipboardUsage);
                number = index;
            }
            if (id == null) throw new InvalidOperationException("No assistant reply to copy in this chat.");
            Check();
            var response = _host.Store.ResponseForCopy(id, number);
            Check();
            await clipboard.WriteAsync(response.Text, token);
            diagnostics.WriteLine($"Copied assistant reply {response.Number}. Clipboard history may retain the text.");
            return;
        }

        if (argument.Length != 0) throw new ArgumentException(ClipboardUsage);
        if (chat.Files.Count >= Attachments.Limit) throw new InvalidOperationException("Attachment limit reached.");
        Check();
        var image = await clipboard.ReadAsync(token);
        Check();
        chat.Files.Add(image);
        int size = image.DataBase64.AsSpan().TrimEnd('=').Length * 3 / 4;
        diagnostics.WriteLine($"Staged clipboard image • {image.Name} • {size:N0} bytes • {chat.Files.Count} attached.");
        diagnostics.WriteLine("Type a message to send. /detach removes all staged files.");
    }
}

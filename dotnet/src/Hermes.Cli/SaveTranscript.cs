using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task SaveTranscriptAsync(Conversation chat, string arguments, CancellationToken token)
    {
        if (SaveCommand.Parse(arguments) is not { } command)
        {
            output.WriteLine(SaveCommand.Usage);
            return;
        }
        if (!CanReviewLocalInput || !LocalTerminal || _editor?.RestoredSteering == true)
            throw new InvalidOperationException("Use /save in an interactive private local chat with private output.");
        if (chat.Session == null) throw new InvalidOperationException("Send a message or resume a chat before using /save.");

        Task<bool> Review(SavePreview preview, CancellationToken ct)
        {
            string redaction = preview.Redacted ? "Additional redaction requested." : "Check the preview for sensitive text.";
            string details = $"New file   {preview.Path}\nFormat   {preview.Format}   •   {preview.ByteCount} UTF-8 bytes\n" +
                $"{preview.MessageCount} messages   •   {preview.ToolCount} tools   •   {preview.AttachmentCount} attachments\n" +
                $"{preview.Omissions}\n{redaction}\n\n--- File preview ---\n{preview.Content}\n--- End of file preview ---";
            return ApproveTerminalSelectionAsync(new("save_transcript", "Save this private conversation to a new file?", details), ct);
        }

        string? path = await _host.SaveAsync(chat.Session.Id, command, Review, token);
        if (path == null) diagnostics.WriteLine("Save declined. No file was written.");
        else output.WriteLine("Saved transcript   " + Clean(path));
    }
}

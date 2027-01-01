using System.Globalization;
using System.Text.Json;
using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    // --interactive can also be fed by a script. A private selection needs an operator at the terminal.
    private bool CanReviewLocalInput => Interactive && CanAsk && _args.Command == "chat" &&
        (!ReferenceEquals(diagnostics, Console.Error) || !Console.IsErrorRedirected);

    private async Task<ReviewedWorkspaceInput?> ReviewTypedReferencesAsync(Conversation chat, string question,
        string line, string prefix, CancellationToken token, string? shortcut = null)
    {
        if (!chat.SelectedWorkspace || chat.Workspace == null)
            throw new InvalidOperationException("Select a local folder with /workspace DIR before referencing files.");
        ReviewedWorkspaceInput? review = null;
        try
        {
            review = await _host.ReviewWorkspaceInputAsync(chat.Session?.Id, question, chat.Workspace, chat.Model,
                ApproveReferencesAsync, token, prefix.Length == 0 ? null : prefix);
            return review;
        }
        finally
        {
            if (review == null && !token.IsCancellationRequested)
            {
                if (chat.Rewind != null)
                    diagnostics.WriteLine("Not sent. Your prompt edit remains open.");
                else if (_editor == null || shortcut != null)
                {
                    chat.ReferenceDraft = new(question, line, shortcut, null);
                    diagnostics.WriteLine("Not sent. Enter /draft to review the unsent prompt again or type a replacement.");
                }
                else
                {
                    _editor.SaveDraft(line);
                    diagnostics.WriteLine("Not sent. Edit the unsent prompt or press Esc to clear it.");
                }
            }
        }
    }

    private Task<bool> ApproveReferencesAsync(ApprovalRequest request, CancellationToken token) =>
        CanReviewLocalInput ? ApproveTerminalSelectionAsync(request, token) : Task.FromResult(false);

    private static bool UnsafePreviewCharacter(char c) => IsUnsafe(c) ||
        char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    private async Task<bool> ApproveTerminalSelectionAsync(ApprovalRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        diagnostics.WriteLine(Clean($"\n{request.ToolName} — {request.Description}"));
        PrintTerminalPreview(request.Details);
        DiscardTerminalInput(token);
        return await ConfirmOnceAsync("Allow once?", token);
    }

    private void PrintTerminalPreview(string details)
    {
        // Preserve the full selection, including CRLF. A standalone carriage return could overwrite a terminal line.
        if (details.Replace("\r\n", "\n").Any(UnsafePreviewCharacter))
        {
            diagnostics.WriteLine("Exact preview with control characters escaped as JSON");
            diagnostics.WriteLine(JsonSerializer.Serialize(details));
        }
        else diagnostics.WriteLine(details);
        diagnostics.Flush();
    }

    private void DiscardTerminalInput(CancellationToken token)
    {
        // A paste can include a second line that looks like an answer. Wait until the full preview is visible.
        if (_editor != null)
            _editor.DiscardTypeahead();
        else if (ReferenceEquals(input, Console.In) && !Console.IsInputRedirected)
        {
            while (Console.KeyAvailable)
            {
                token.ThrowIfCancellationRequested();
                Console.ReadKey(intercept: true);
            }
        }
    }
}

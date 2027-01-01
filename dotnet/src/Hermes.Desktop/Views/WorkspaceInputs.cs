using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static string EditablePrompt(string content)
    {
        var original = AttachedContext.Original(content);
        return WorkspaceReferences.HasReferences(original) ? original : content;
    }

    private async Task RetryWorkspaceInputAsync(ChatViewModel chat, ChatMessage prompt)
    {
        if (chat.Id == null || chat.Remote || chat.Submitting || chat.Busy || chat.Removed) return;
        var host = _host;
        chat.Submitting = true;
        try
        {
            var review = await ReviewInputAsync(chat, prompt.Content, "Retry in branch", saved: true,
                files: (prompt.Attachments ?? []).Select(file => file.Name));
            if (review == null || _current != chat || _closing || _host != host || chat.Busy || chat.Removed) return;
            var draft = LiteralDraft(EditablePrompt(prompt.Content));
            var files = prompt.Attachments?.ToArray() ?? [];
            SavedInputs.Validate(new("chat", chat.Id, draft, files, false));
            var (branch, input) = host.BranchForReviewedRetry(chat.Id, prompt, review, draft);
            if (files.Length != 0)
                SavedInputs.Save(host.Profile, "local", [new("chat", branch.Id, "", files, false)]);
            await OpenAsync(branch.Id);
            var child = _current;
            if (_closing || _host != host || _gateway != null || child.Id != branch.Id || child.Draft != draft ||
                child.DraftConflict || !child.Files.SequenceEqual(files) || !child.CanPost || child.Busy ||
                child.Archived || child.Removed || child.LocalQueue.Count != 0 || child.NeedsProviderReview) return;
            await RunLocalTurnsAsync(child, new ChatMessage("user", input.Message, Attachments: files),
                draft, workspaceInput: input);
        }
        finally { chat.Submitting = false; }
    }

    private async Task<ReviewedWorkspaceInput?> ReviewInputAsync(ChatViewModel chat, string text, string action,
        bool saved = false, Window? owner = null, IEnumerable<string>? files = null)
    {
        var host = _host;
        var id = chat.Id;
        var model = chat.Model;
        var workspace = chat.Workspace;
        var result = await host.ReviewWorkspaceInputAsync(id, text, workspace, model, ShowAsync,
            _lifetime.Token, saved: saved);
        if (result != null && !Current())
            throw new InvalidOperationException("The selected conversation changed. Review the files again.");
        return result;

        bool Current() => host == _host && !_closing && !_checkingClose && _current == chat && chat.HasComposer &&
            chat.Id == id && chat.Model == model && chat.Workspace == workspace && !chat.Remote;

        Task<bool> ShowAsync(ApprovalRequest request, CancellationToken token)
        {
            Task<bool> OpenAsync()
            {
                if (!Current() || owner is { IsVisible: false }) return Task.FromResult(false);
                var sheet = new Sheet("Review workspace context", action, 750, 690);
                sheet.Cancel.Content = "Keep editing";
                sheet.Form.Children.Add(Ui.Label(chat.Title, "section"));
                sheet.Form.Children.Add(Ui.Label(request.Description));
                string names = string.Join(", ", files ?? chat.Files.Select(file => file.Name));
                if (names.Length > 0) sheet.Form.Children.Add(Ui.Label("Also attached  ·  " + names, "muted"));
                sheet.Form.Children.Add(new SelectableTextBlock
                {
                    Name = "ReferencePreview", FontFamily = Ui.Font("MonoFont"), Text = request.Details,
                    TextWrapping = TextWrapping.Wrap, FontSize = 13
                });
                return sheet.OpenAsync(owner ?? this, sheet.Cancel, token);
            }

            return owner == null ? OnDispatcherAsync(OpenAsync, token) : OpenNestedAsync();
            async Task<bool> OpenNestedAsync() => await Dispatcher.UIThread.InvokeAsync(OpenAsync);
        }
    }
}

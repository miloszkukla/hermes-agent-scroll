using Avalonia.Controls;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string ModelControlHint =
        "Use /model or /reasoning in an idle private chat with an empty queue. Nothing was sent or changed.";

    private static bool ModelControl(ReadOnlySpan<char> line) => Matches(line, "/model") || Matches(line, "/reasoning");

    internal static void ClearReasoning(ChatViewModel chat)
    {
        if (chat.Busy || chat.Submitting) return;
        chat.Reasoning = null;
        chat.ShowNotice("Direct messages will use configured reasoning again.");
    }

    private async Task SessionModelAsync(ChatViewModel chat, string? draft = null)
    {
        var host = _host;
        if (chat.HasBrowser)
        {
            chat.Warning = ReaderOnly;
            return;
        }
        if (chat.Submitting || !CanManageProfile(chat, host) || chat.ApiManaged || chat.Removed || chat.DraftConflict)
        {
            chat.Warning = ModelControlHint;
            return;
        }
        var original = chat.Draft;
        var id = chat.Id;
        var model = chat.Model;
        var workspace = chat.Workspace;
        var speed = chat.Fast;
        var prior = chat.Reasoning;
        var token = _lifetime.Token;
        bool Current() => CanManageProfile(chat, host) && !token.IsCancellationRequested && chat.Id == id &&
            chat.Model == model && chat.Workspace == workspace && chat.Draft == original && !chat.DraftConflict &&
            chat.LocalQueue.Count == 0 && !chat.WorkingElsewhere && !chat.HasBrowser && chat.Fast == speed && chat.Reasoning == prior;
        try
        {
            string line = draft ?? "/model";
            if (line.Any(char.IsControl)) throw new ArgumentException(ModelControlHint);
            var words = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            var command = ModelOptionsCommand.Parse(words[0], words.ElementAtOrDefault(1));
            chat.Warning = null;
            if (command.Reasoning && command.Reset)
            {
                ClearReasoning(chat);
                await RestoreAsync();
                return;
            }
            if (command.Reasoning && command.Status)
            {
                await RestoreAsync();
                var value = host.Settings.Effort;
                chat.ShowNotice(chat.Reasoning != null ? chat.ReasoningLabel :
                    string.IsNullOrEmpty(value) ? "Reasoning · provider default" :
                    ModelOptionsCommand.IsLevel(value) ? "Configured reasoning · " + value : "Using configured reasoning.");
                return;
            }
            if (!Current()) throw new InvalidOperationException(ModelControlHint);
            chat.Submitting = true;
            if (command.Pick || command.Status)
            {
                var sheet = new Sheet("Model for this conversation", "Review", 610, 415);
                var target = Ui.Input(chat.NeedsProviderReview ? host.Settings.Model : model, "Model ID");
                var levels = new[] { "Configured effort", "none", "minimal", "low", "medium", "high", "xhigh", "max" };
                var effort = new ComboBox { ItemsSource = levels, SelectedItem = command.Effort ?? levels[0] };
                sheet.Form.Children.Add(Ui.Label("Use the configured provider for this private conversation. Other conversations keep their own model.", "muted"));
                sheet.Form.Children.Add(Ui.Field("Model ID", target));
                sheet.Form.Children.Add(Ui.Field("Reasoning for direct messages", effort));
                sheet.Form.Children.Add(Ui.Label("Availability depends on the provider and model. More reasoning can increase the cost.", "muted"));
                if (!await sheet.OpenAsync(this, target, token)) return;
                if (!Current()) throw new InvalidOperationException(ModelControlHint);
                string selected = target.Text?.Trim() ?? "";
                ModelOptionsCommand.ValidateId(selected);
                command = ModelOptionsCommand.Parse("/model", effort.SelectedIndex > 0
                    ? selected + " --session --reasoning " + effort.SelectedItem : selected + " --session");
            }
            if (command.Effort != null && chat.Fast != null)
                throw new InvalidOperationException("Use /fast normal before changing reasoning.");
            if (command.Effort != null && chat.Files.Count != 0)
                throw new InvalidOperationException("Resolve pending attachments before changing reasoning.");
            var review = host.ReviewModelOptions(id, model, workspace, command);
            var confirm = new Sheet("Review model and charges", "Apply to this chat", 710, 585);
            confirm.Form.Children.Add(Ui.Label("Private conversation", "section"));
            ShowReviewText(confirm, review.Details, "Provider, model, reasoning and possible charges", 19);
            if (!await confirm.OpenAsync(this, confirm.Cancel, token)) return;
            if (!Current() || command.Effort != null && chat.Files.Count != 0)
                throw new InvalidOperationException(ModelControlHint);
            var selectedOptions = host.ConfirmModelOptions(review, confirmed: true);
            chat.Model = selectedOptions.Model;
            chat.NeedsProviderReview = false;
            chat.Fast = null;
            chat.Reasoning = selectedOptions.Reasoning;
            await RestoreAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { chat.Warning = Ui.Error(ex); }
        finally { chat.Submitting = false; }

        Task RestoreAsync() => draft != null && chat.Draft == draft
            ? RestoreCommandDraftAsync(chat, draft.TrimStart()) : Task.CompletedTask;
    }
}

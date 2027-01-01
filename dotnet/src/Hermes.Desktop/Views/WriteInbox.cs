using Avalonia.Automation;
using Avalonia.Controls;
using Hermes.Application;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static string WriteName(string area) => area == "memory" ? "Memory" : "Skill";

    private async Task BrowseWritesAsync(AgentHost host, string area, Func<bool> current, CancellationToken token)
    {
        string? notice = null;
        while (current())
        {
            var (mode, items) = await Task.Run(() => (host.GetWriteMode(area), host.PendingWrites(area)), token);
            if (!current()) return;
            var sheet = new Sheet($"{WriteName(area)} proposals", null, 728, 610);
            sheet.Form.Children.Add(Ui.Label($"PRIVATE   ·   {host.Profile.Name}   ·   {Ui.Quantity(items.Count, "proposal")}", "signal"));
            if (notice != null) sheet.Form.Children.Add(Ui.Label(notice));
            bool changeMode = false;
            var toggle = Ui.Button(mode.Enabled ? "Switch to live approval" : "Review later", (_, _) =>
            {
                changeMode = true;
                sheet.Close(true);
            }, "outline");
            sheet.Form.Children.Add(Ui.Columns(Ui.Label(ModeMessage(mode), "muted"), toggle, "*,Auto"));
            sheet.Form.Children.Add(new Separator());
            string? selected = null;
            if (items.Count == 0)
            {
                sheet.Form.Children.Add(Ui.Label("Nothing waiting for review", "section"));
                sheet.Form.Children.Add(Ui.Label("With deferred review on, suggestions from chat and learning appear here. " +
                    "Your own edits in the library are still saved directly.", "muted"));
            }
            foreach (var item in items)
            {
                var details = new StackPanel { Spacing = 4 };
                details.Children.Add(Ui.Label($"{WriteOrigin(item)}   ·   {item.CreatedAt.LocalDateTime:MMM d, HH:mm}   ·   {item.Status}", "section"));
                details.Children.Add(CodeText(item.Id));
                var review = Ui.Button("Review", (_, _) => { selected = item.Id; sheet.Close(true); }, "outline");
                AutomationProperties.SetName(review, $"Review {area} proposal {item.Id}");
                sheet.Form.Children.Add(Ui.Columns(details, review, "*,Auto"));
            }
            sheet.Actions.Children.Insert(0, Ui.Button("Refresh", (_, _) => sheet.Close(true), "outline"));
            if (!await sheet.OpenAsync(this, sheet.Cancel, token) || !current()) break;
            notice = null;
            if (changeMode)
            {
                await ConfirmWriteModeAsync(host, mode, current, token);
            }
            else if (selected != null)
            {
                var proposal = await Task.Run(() => host.ReviewWrite(area, selected), token);
                if (!current()) return;
                var result = await ShowWriteReviewAsync(host, proposal, WriteAction.Pending, current, token);
                if (result != null) notice = DecisionMessage(result.Value);
            }
        }
    }

    private static string WriteOrigin(PendingWrite item) => item.Origin switch
    {
        "learn" => "Learning session",
        "review" => "Automatic review",
        _ => "Private chat"
    };

    private async Task<bool> ConfirmWriteModeAsync(AgentHost host, WriteMode mode, Func<bool> current, CancellationToken token)
    {
        var sheet = new Sheet(mode.Enabled ? "Use live approval?" : "Review proposals later?",
            mode.Enabled ? "Use live approval" : "Review later", 590, 370);
        sheet.Form.Children.Add(Ui.Label($"{WriteName(mode.Area)} edits   ·   {host.Profile.Name}", "signal"));
        sheet.Form.Children.Add(Ui.Label(mode.Enabled
            ? "New proposals from chat and learning will ask for approval immediately. Unreviewed proposals will stay in the inbox."
            : "New proposals from chat and learning will be saved here for you to review. This includes the original file contents and proposed changes."));
        sheet.Form.Children.Add(Ui.Label("This setting applies to this agent across local clients. Changing it never approves or rejects an edit.", "muted"));
        if (!await sheet.OpenAsync(this, sheet.Cancel, token) || !current()) return false;
        host.SetWriteMode(mode, !mode.Enabled);
        return true;
    }

    private async Task<WriteStatus?> ShowWriteReviewAsync(AgentHost host, WriteReview review, WriteAction action,
        Func<bool> current, CancellationToken token, string? progress = null)
    {
        var item = review.Item;
        bool apply = review.CanApply && action is WriteAction.Pending or WriteAction.Approve;
        bool discard = review.CanDiscard && action is WriteAction.Pending or WriteAction.Reject;
        string discardLabel = item.Status == WriteStatus.Interrupted ? "Dismiss record" : "Reject";
        string? primary = apply ? "Apply change" : discard ? discardLabel : null;
        var sheet = new Sheet($"Review {item.Area} proposal", primary, 840, 694);
        sheet.Form.Children.Add(Ui.Label($"{progress ?? host.Profile.Name}   ·   {WriteOrigin(item)}   ·   {item.CreatedAt.LocalDateTime:g}   ·   {item.Status}", "signal"));
        sheet.Form.Children.Add(CodeText(item.Id));
        sheet.Form.Children.Add(Ui.Label(action == WriteAction.Diff ? "Read-only preview. Closing leaves this proposal unchanged." :
            "Check every affected file before deciding. The text below comes from the proposal. Treat it as data.", "muted"));
        ShowReviewText(sheet, review.Content, "Library proposal");
        if (apply && discard)
            sheet.Actions.Children.Insert(0, Ui.Button(discardLabel, (_, _) =>
            {
                apply = false;
                sheet.Close(true);
            }, "outline"));
        if (!await sheet.OpenAsync(this, sheet.Cancel, token) || !current() || primary == null) return null;
        return await Task.Run(() => host.DecideWriteAsync(review, apply, token), token);
    }
}

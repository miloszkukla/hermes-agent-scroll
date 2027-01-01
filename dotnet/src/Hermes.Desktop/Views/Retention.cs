using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.LocalModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string RetentionQueueWarning =
        "Use /autoprune in an idle private chat on this device. Nothing was queued or sent.";
    private AgentHost? _lowSpaceProfile;

    private void ReviewRetention(object? sender, RoutedEventArgs e) => Run(() => RetentionAsync(_current));

    private async Task OpenProfileAsync(DesktopLaunch launch, bool check)
    {
        string? notice = null;
        if (check)
        {
            var token = _lifetime.Token;
            var (run, ask) = await Task.Run(() => _host.Retention.StartPrivateClient(token), token);
            if (_closing || token.IsCancellationRequested) return;
            if (ask) _lowSpaceProfile = _host;
            if (run.Ran) notice = run.Summary;
        }
        if (_closing) return;
        AddHandler(KeyDownEvent, Shortcuts, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DropEvent, Dropped);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        StartingProfile.IsVisible = false;
        Shell.IsVisible = true;
        await StartAsync(launch);
        if (notice != null && !_current.HasWarning && !_closing) _current.ShowNotice(notice);
    }

    private async Task RetentionAsync(ChatViewModel chat, string? draft = null)
    {
        if (chat.Submitting) return;
        var host = _host;
        if (!CanManageProfile(chat, host))
        {
            chat.Warning = RetentionQueueWarning;
            return;
        }
        var originalDraft = chat.Draft;
        var id = chat.Id;
        var token = _lifetime.Token;
        bool Current() => CanManageProfile(chat, host) && chat.Id == id && chat.Draft == originalDraft &&
            !token.IsCancellationRequested && !chat.DraftConflict;
        bool CanChange() => Current() && chat.LocalQueue.Count == 0 &&
            (id == null || !host.ChatInUse(id) && host.Store.Get(id) is { Archived: false, ApiManaged: false } &&
                host.Store.QueuedInputs(id).Count == 0);

        chat.Submitting = true;
        chat.Warning = null;
        try
        {
            var fields = draft?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
            if (fields.Length > 2) throw new ArgumentException("Use /autoprune status, on, off or later.");
            string? action = fields.ElementAtOrDefault(1)?.ToLowerInvariant();
            if (action is null or "status")
            {
                var status = await Task.Run(() => host.Retention.Status(token), token);
                if (!Current()) return;
                _lowSpaceProfile = status.ShouldAsk ? host : null;
                DiskReminder.IsVisible = status.ShouldAsk;
                action = await RetentionStatusAsync(host.Profile.Name, status, CanChange(), token);
            }
            if (action != null && Current())
            {
                if (!CanChange()) throw new InvalidOperationException(RetentionQueueWarning);
                var review = await Task.Run(() => host.Retention.Review(action, token), token);
                if (!CanChange()) return;
                var accept = review.Choice switch
                {
                    RetentionChoice.On => "Enable automatic deletion",
                    RetentionChoice.Off => "Keep all chats",
                    RetentionChoice.Later => "Snooze reminder",
                    _ => throw new InvalidOperationException("Choose on, off or later.")
                };
                var confirmation = new Sheet("Review chat retention", accept, 680, 525);
                if (review.Choice == RetentionChoice.On)
                {
                    confirmation.Accept.Classes.Remove("primary");
                    confirmation.Accept.Classes.Add("danger");
                }
                confirmation.Form.Children.Add(Ui.Label(review.Current.Summary, "muted"));
                ShowReviewText(confirmation, review.Details, "Full retention terms", 12);
                if (!await confirmation.OpenAsync(this, confirmation.Cancel, token) || !Current()) return;
                if (!CanChange()) throw new InvalidOperationException(RetentionQueueWarning);
                var updated = await Task.Run(() => host.Retention.Apply(review, token), token);
                if (!Current()) return;
                _lowSpaceProfile = updated.ShouldAsk ? host : null;
                DiskReminder.IsVisible = updated.ShouldAsk;
                if (!updated.Healthy) chat.Warning = updated.Summary;
                else chat.ShowNotice(review.Choice switch
                {
                    RetentionChoice.On => "Automatic deletion enabled for future archives. No chats were deleted.",
                    RetentionChoice.Off => "Automatic deletion and low-disk reminders are off.",
                    _ => "Reminder snoozed for seven days. Automatic deletion remains " + (updated.Enabled ? "on." : "off.")
                });
            }
            if (draft != null && Current()) await RestoreCommandDraftAsync(chat, draft.TrimStart());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_host == host && !_closing) chat.Warning = Ui.Error(ex);
        }
        finally { chat.Submitting = false; }
    }

    private async Task<string?> RetentionStatusAsync(string profile, RetentionStatus status, bool canChange, CancellationToken token)
    {
        var sheet = new Sheet("Automatic chat deletion", null, 660, 545);
        string state = !status.Healthy ? "UNAVAILABLE" : status.Enabled ? "ON" : "OFF";
        sheet.Form.Children.Add(Ui.Label($"{state}   ·   {profile}   ·   LOCAL DEVICE", "signal"));
        if (status.Healthy)
        {
            string free = status.FreeBytes == null ? "Unavailable" : LocalModelInspector.Size(status.FreeBytes);
            string data = status.EstimateAvailable ? LocalModelInspector.Size(status.EstimatedBytes) : "Unavailable";
            string count = status.EstimateAvailable ? status.EligibleCount.ToString("N0") : "Unknown";
            sheet.Form.Children.Add(Ui.Columns(Ui.Label("Eligible chats", "muted"), Ui.Label(count, "section"), "*,Auto"));
            sheet.Form.Children.Add(Ui.Columns(Ui.Label("Estimated message data", "muted"), Ui.Label(data, "section"), "*,Auto"));
            sheet.Form.Children.Add(Ui.Columns(Ui.Label(status.LowSpace ? "Free space   ·   Low" : "Free space", "muted"),
                Ui.Label(free, "section"), "*,Auto"));
            if (status.Truncated) sheet.Form.Children.Add(Ui.Label("Estimate covers the first 100 candidates.", "muted"));
            if (status.SnoozedUntil is { } reminder) sheet.Form.Children.Add(Ui.Label($"Reminder snoozed until {reminder.ToLocalTime():g}", "muted"));
        }
        else sheet.Form.Children.Add(Ui.Label(status.Summary, "error"));
        if (status.ActivatedAt is { } activated)
            sheet.Form.Children.Add(Ui.Label($"Enabled   {activated.ToLocalTime():g}", "muted"));
        if (status.LastRun is { } last)
            sheet.Form.Children.Add(Ui.Label($"Last check   {last.ToLocalTime():g}", "muted"));
        if (status.NextRun is { } next)
            sheet.Form.Children.Add(Ui.Label($"Next check no earlier than   {next.ToLocalTime():g}", "muted"));
        if (status.Healthy)
        {
            sheet.Form.Children.Add(Ui.Label("Which chats can be deleted?", "section"));
            sheet.Form.Children.Add(Ui.Label("Only eligible private chats archived after you enable this setting. Both inactivity and archive age must reach 90 full days. Pinned chats, linked work and unsent drafts are protected."));
            sheet.Form.Children.Add(Ui.Label("Deletion is permanent. It includes saved messages and their attachments. Keep a backup of anything you may need later. Changing this setting does not delete anything immediately.", "muted"));
            if (!canChange) sheet.Form.Children.Add(Ui.Label("Finish the current turn and resolve queued input before changing this setting.", "muted"));
        }
        string? selected = null;
        void Add(string name, string choice) =>
            sheet.Actions.Children.Insert(0, Ui.Button(name, (_, _) =>
            {
                selected = choice;
                sheet.Close(true);
            }, "outline"));
        if (status.Healthy && canChange)
        {
            if (status.Choice is RetentionChoice.Undecided or RetentionChoice.Later) Add("Remind me later", "later");
            if (status.Choice != RetentionChoice.Off) Add("Keep all chats", "off");
            if (!status.Enabled) Add("Review deletion", "on");
        }
        return await sheet.OpenAsync(this, sheet.Cancel, token) ? selected : null;
    }
}

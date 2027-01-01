using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task DiffCommandAsync(ChatViewModel chat, string command)
    {
        try
        {
            var request = WorkspaceDiff.Parse(command[5..]);
            if (await ShowChangesAsync(request) && chat.Draft.Trim() == command) chat.Draft = "";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_current == chat && !_closing) chat.Warning = Ui.Error(ex);
        }
    }

    private async Task<bool> ShowChangesAsync(WorkspaceDiff? request = null, bool read = true)
    {
        var chat = _current;
        var host = _host;
        if (chat.Remote || chat.ApiManaged || chat.RunsLocalModel || host.Settings.Ssh != null || host.Settings.Docker != null)
            throw new InvalidOperationException("Choose a private conversation with a local project to inspect changes.");
        if (chat.Workspace == null && !await PickProjectAsync()) return false;
        if (_current != chat || _closing || _host != host || chat.Workspace is not { } workspace) return false;
        if (request != null && _inspector == "Git changes") HideInspector();
        if (OpenInspector("Git changes") is not { } panel) return false;
        var token = _inspectorStop!.Token;
        var selected = request ?? new WorkspaceDiff(DiffScope.All, false, []);
        var mode = new ComboBox
        {
            ItemsSource = new[] { "Working tree", "Staged changes", "All Git changes", "Chat checkpoints" },
            SelectedIndex = (int)selected.Scope, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var stats = new CheckBox { Content = "Summary only", IsChecked = selected.StatOnly };
        var output = CodeText("");
        var status = Ui.Label("", "muted");
        var refresh = new Button { Content = "View changes", Classes = { "outline" } };
        var copy = Ui.Button("Copy", (s, _) => Run(() => Ui.CopyAsync((Button)s!, output.Text ?? "")), "compact");
        refresh.Click += (_, _) => Run(InspectAsync);
        copy.IsEnabled = false;
        panel.Children.Add(Ui.Label(workspace, "muted"));
        if (selected.Paths.Count > 0) panel.Children.Add(Ui.Label(string.Join("\n", selected.Paths), "section"));
        panel.Children.Add(Ui.Field("Compare", mode));
        panel.Children.Add(stats);
        panel.Children.Add(Ui.Row(refresh, copy));
        panel.Children.Add(status);
        panel.Children.Add(output);
        mode.SelectionChanged += (_, _) => Reset();
        stats.IsCheckedChanged += (_, _) => Reset();
        if (read) await InspectAsync();
        return true;

        void Reset()
        {
            copy.IsEnabled = false;
            output.Text = "";
            status.Text = "Choose View changes to refresh.";
        }

        async Task InspectAsync()
        {
            if (token.IsCancellationRequested || !refresh.IsEnabled || mode.SelectedIndex < 0) return;
            if (chat != _current || _host != host || chat.Workspace != workspace)
            {
                Reset();
                status.Text = "The selected project changed. Reopen this panel.";
                return;
            }
            var choice = selected with { Scope = (DiffScope)mode.SelectedIndex, StatOnly = stats.IsChecked == true };
            string? session = chat.Id;
            refresh.IsEnabled = mode.IsEnabled = stats.IsEnabled = copy.IsEnabled = false;
            output.Text = "";
            status.Text = "Reading changes…";
            try
            {
                bool Current() => !token.IsCancellationRequested && _host == host && chat == _current && !_closing &&
                    !chat.Removed && _gateway == null && chat.Workspace == workspace && session == chat.Id;
                Task<bool> Review(ApprovalRequest permission, CancellationToken ct) => OnDispatcherAsync(async () =>
                {
                    if (!Current()) return false;
                    var review = new Sheet("Review shared Git metadata", "Read once", 720, 510);
                    review.Form.Children.Add(Ui.Label(permission.Description));
                    review.Form.Children.Add(CodeText(permission.Details));
                    review.Form.Children.Add(Ui.Label("This review is local. No changes will be sent to a model.", "muted"));
                    return await review.OpenAsync(this, review.Cancel, ct) && Current();
                }, ct);
                string report = await Task.Run(() => host.WorkspaceDiffAsync(session, workspace, choice, token, Review), token);
                if (!Current()) return;
                output.Text = report;
                copy.IsEnabled = !string.IsNullOrEmpty(report);
                status.Text = choice.Scope == DiffScope.Session ? "Edits retained in this chat, in order." :
                    "Local snapshot. Refresh after changing a file.";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException) { status.Text = Ui.Error(ex); }
            finally
            {
                refresh.IsEnabled = mode.IsEnabled = stats.IsEnabled = true;
            }
        }
    }
}

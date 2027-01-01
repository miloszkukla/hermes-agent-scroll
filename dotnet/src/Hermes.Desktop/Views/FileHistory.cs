using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Tools;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task FileHistoryAsync(string? path = null)
    {
        if (_current.Remote) throw new InvalidOperationException("File history belongs to a local project chat.");
        if (_current is not { Id: { } id, Busy: false, Archived: false } chat)
            throw new InvalidOperationException("Choose a completed conversation before opening file history.");
        var host = _host;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = lifetime.Token;
        var entries = await Task.Run(() => host.FileHistory(id, path), token);
        if (chat != _current || host != _host) return;
        var dialog = new Sheet("File history", null, 730, 700);
        var query = Ui.Input("", "Filter by file name");
        var list = new StackPanel { Spacing = 8 };
        var paging = new StackPanel { Spacing = 12, Orientation = Orientation.Horizontal };
        int offset = 0;
        const int pageSize = 20;
        WorkspaceFileChange? selected = null;
        FileRecoveryCommand? recovery = null;
        string? destination = null;
        bool loading = false;
        void Recover(FileRecoveryCommand choice)
        {
            if (loading || !dialog.IsVisible) return;
            recovery = choice;
            dialog.Close();
        }
        async Task InspectAsync(WorkspaceFileChange entry)
        {
            if (loading || !dialog.IsVisible) return;
            loading = true;
            try
            {
                var version = await host.InspectFileAsync(id, entry.CheckpointId, entry.Path, token);
                if (!dialog.IsVisible || token.IsCancellationRequested) return;
                destination = await CompareVersionAsync(dialog, version, token);
                if (destination == null) return;
                selected = entry;
                dialog.Close();
            }
            catch (Exception ex) { if (dialog.IsVisible) dialog.Fail(ex); }
            finally { loading = false; }
        }

        void Render()
        {
            list.Children.Clear();
            paging.Children.Clear();
            var matches = entries.Where(item => item.Path.Contains(query.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0)
            {
                list.Children.Add(Ui.Label(entries.Count == 0 ? "No saved edits for this selection." : "No files match this search.", "muted"));
                return;
            }
            foreach (var item in matches.Skip(offset).Take(pageSize))
            {
                string kind = !item.ExistedBefore ? "CREATED" : item.ExistsAfter ? "EDITED" : "DELETED";
                var details = new StackPanel { Spacing = 4 };
                details.Children.Add(Ui.Label($"{kind}   //   {item.CreatedAt.ToLocalTime():MMM d, yyyy   HH:mm:ss}", "signal"));
                details.Children.Add(Ui.Label(item.Path, "section"));
                var inspect = Ui.Button("Compare", (_, _) => _ = InspectAsync(item), "outline");
                AutomationProperties.SetName(inspect, "Compare " + item.Path);
                if (item.ExistedBefore)
                {
                    var keep = Ui.Button("Keep…", (_, _) =>
                        Recover(new(FileRecoveryAction.Retain, item.CheckpointId, item.Path)), "outline");
                    AutomationProperties.SetName(keep, "Keep earlier version of " + item.Path);
                    list.Children.Add(Ui.Columns(details, Ui.Row(inspect, keep), "*,Auto"));
                }
                else list.Children.Add(Ui.Columns(details, inspect, "*,Auto"));
            }
            if (matches.Length <= pageSize) return;
            var back = Ui.Button("Previous", (_, _) => { offset -= pageSize; Render(); }, "outline");
            var more = Ui.Button("Next", (_, _) => { offset += pageSize; Render(); }, "outline");
            back.IsEnabled = offset > 0;
            more.IsEnabled = offset + pageSize < matches.Length;
            paging.Children.Add(back);
            paging.Children.Add(Ui.Label($"{offset + 1:N0}–{Math.Min(matches.Length, offset + pageSize):N0} of {matches.Length:N0}", "muted"));
            paging.Children.Add(more);
        }
        dialog.Form.Children.Add(Ui.Label("Changes made with the file tools in this live conversation. Compare an edit or save the earlier text as a new file. Shell commands and edits made elsewhere are excluded.", "muted"));
        dialog.Form.Children.Add(Ui.Label("Use Keep to review saving one earlier version in the private profile for later sessions.", "muted"));
        dialog.Form.Children.Add(Ui.Button("Retained versions…", (_, _) =>
            Recover(new(FileRecoveryAction.List, "", "")), "outline"));
        if (!string.IsNullOrEmpty(path)) dialog.Form.Children.Add(Ui.Label(path, "section"));
        if (entries.Count > 1) dialog.Form.Children.Add(query);
        dialog.Form.Children.Add(paging);
        dialog.Form.Children.Add(list);
        query.TextChanged += (_, _) => { offset = 0; Render(); };
        Render();
        await dialog.OpenAsync(this, token: token);
        await lifetime.CancelAsync();
        if (recovery != null && chat == _current && host == _host && chat.Id == id && !_closing)
        {
            await FileRecoveryAsync(chat, recovery);
            return;
        }
        if (selected == null || destination == null || chat != _current || host != _host || _closing) return;
        var saved = await host.SaveVersionAsync(id, selected.CheckpointId, selected.Path, destination,
            (request, ct) => ApproveAsync(chat, request, ct), _lifetime.Token);
        if (saved.IsError) chat.Warning = saved.Content;
        else if (_current == chat)
        {
            HideInspector();
            Status.Text = saved.Content;
        }
    }

    private static async Task<string?> CompareVersionAsync(Window owner, WorkspaceFileVersion version, CancellationToken token,
        bool retained = false)
    {
        var entry = version.Change;
        var sheet = new Sheet(retained ? "Retained file" : "File version", entry.ExistedBefore ? "Review copy" : null, 840, 740);
        sheet.Cancel.Content = "Back";
        var options = retained ? new[] { "Changes", "Retained", "Current" } : ["Changes", "Before", "After"];
        var mode = new ComboBox { ItemsSource = options, SelectedIndex = version.AfterAvailable ? 0 : 1, MinWidth = 148 };
        AutomationProperties.SetName(mode, "Version view");
        sheet.Form.Children.Add(Ui.Columns(Ui.Label(entry.Path, "section"), mode, "*,Auto"));
        sheet.Form.Children.Add(Ui.Label($"{entry.CreatedAt.ToLocalTime():f}    ·    {entry.Description}", "muted"));
        if (!version.AfterAvailable)
            sheet.Form.Children.Add(Ui.Label(retained ? "The current file is unavailable for comparison. The retained version is still available." :
                "The edited file no longer matches this checkpoint. The saved earlier version is still available.", "error"));
        var code = CodeText("");
        code.TextWrapping = TextWrapping.NoWrap;
        var viewer = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = code, MaxHeight = 340, MinHeight = 142, Padding = new(12)
        };
        viewer.Bind(BackgroundProperty, new DynamicResourceExtension("Code"));
        sheet.Form.Children.Add(viewer);
        var pager = new StackPanel { Spacing = 8, Orientation = Orientation.Horizontal };
        sheet.Form.Children.Add(pager);
        string current = "";
        int page = 0;
        var pages = new List<int>();
        void Read()
        {
            viewer.Offset = default;
            code.Text = current[pages[page]..pages[page + 1]];
            pager.Children.Clear();
            pager.IsVisible = pages.Count > 2;
            if (!pager.IsVisible) return;
            var back = Ui.Button("Previous", (_, _) => { page--; Read(); });
            var next = Ui.Button("Next", (_, _) => { page++; Read(); });
            back.IsEnabled = page > 0;
            next.IsEnabled = page + 2 < pages.Count;
            pager.Children.Add(back);
            pager.Children.Add(Ui.Label($"Page {page + 1:N0} of {pages.Count - 1:N0}", "muted"));
            pager.Children.Add(next);
        }
        void ShowVersion()
        {
            current = mode.SelectedIndex switch
            {
                1 => version.BeforeText ?? "This edit created the file.",
                2 when version.AfterAvailable => version.AfterText ?? (retained ? "No current file." : "This edit deleted the file."),
                _ => version.Diff ?? "Comparison unavailable."
            };
            if (current.Length == 0) current = mode.SelectedIndex == 0 ? "No text changes." : "Empty file.";
            page = 0;
            pages.Clear();
            pages.Add(0);
            for (int end = 24000; end < current.Length; end += 24000)
                pages.Add(char.IsHighSurrogate(current[end - 1]) ? end - 1 : end);
            pages.Add(current.Length);
            Read();
        }
        mode.SelectionChanged += (_, _) => ShowVersion();
        ShowVersion();
        string? destination = null;
        if (entry.ExistedBefore)
        {
            string initial = Path.Combine(Path.GetDirectoryName(entry.Path) ?? "",
                Path.GetFileNameWithoutExtension(entry.Path) + ".previous" + Path.GetExtension(entry.Path));
            var name = Ui.Input(initial, "New relative path");
            sheet.Form.Children.Add(Ui.Field("Save earlier version as", name,
                "Review the complete new file before saving. Existing paths cannot be overwritten."));
            sheet.Save = () =>
            {
                if (string.IsNullOrWhiteSpace(name.Text)) throw new ArgumentException("Enter a new project file name.");
                destination = name.Text.Trim();
                return Task.CompletedTask;
            };
        }
        return await sheet.OpenAsync(owner, token: token) ? destination : null;
    }
}

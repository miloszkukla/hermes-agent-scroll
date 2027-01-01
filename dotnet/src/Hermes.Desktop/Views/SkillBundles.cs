using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Tools;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task BrowseBundlesAsync(ChatViewModel chat, string? draft = null)
    {
        if (chat.Submitting) return;
        var host = _host;
        if (!CanOpenSkillControls(chat, host))
        {
            chat.Warning = BundleQueueWarning;
            return;
        }
        var token = _lifetime.Token;
        var originalDraft = chat.Draft;
        bool Current() => CanOpenSkillControls(chat, host) && chat.Draft == originalDraft && !token.IsCancellationRequested;
        chat.Warning = null;
        chat.Submitting = true;
        try
        {
            if (!host.Settings.Allows(Toolset.Skills) || !host.Profile.Load().Allows(Toolset.Skills))
                throw new InvalidOperationException("Enable Skills to manage bundles in this profile.");
            var fields = draft?.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            string filter = fields is { Length: 2 } ? fields[1].Trim() : "";
            if (filter.Equals("list", StringComparison.OrdinalIgnoreCase)) filter = "";
            string? notice = null;
            while (Current())
            {
                var entries = await Task.Run(() => KnownBundles(host), token);
                if (!Current()) return;
                var sheet = new Sheet("Skill bundles", null, 780, 630);
                sheet.Form.Children.Add(Ui.Label($"PRIVATE   ·   {host.Profile.Name}   ·   {Ui.Quantity(entries.Count, "bundle")}", "signal"));
                sheet.Form.Children.Add(Ui.Label("Use one slash command to load several guides in order. You’ll review the combined message before it is sent.", "muted"));
                if (notice != null) sheet.Form.Children.Add(Ui.Label(notice));
                foreach (string issue in host.Bundles.Issues.Take(3)) sheet.Form.Children.Add(Ui.Label(issue, "error"));
                var search = Ui.Input(filter, "Find a bundle or skill");
                var items = new StackPanel { Spacing = 16 };
                sheet.Form.Children.Add(search);
                sheet.Form.Children.Add(items);
                string? action = null;
                SkillBundleInfo? selected = null;
                Button Choose(string title, string verb, SkillBundleInfo? item = null, string style = "outline")
                {
                    var button = Ui.Button(title, (_, _) =>
                    {
                        action = verb;
                        selected = item;
                        sheet.Close(true);
                    }, style);
                    if (item != null) AutomationProperties.SetName(button, $"{title} /{item.Slug}");
                    return button;
                }
                void Filter()
                {
                    filter = search.Text?.Trim() ?? "";
                    items.Children.Clear();
                    int seen = 0;
                    foreach (var item in entries)
                    {
                        string members = string.Join("  →  ", item.Skills);
                        if (!(item.Name + " /" + item.Slug + " " + item.Description + " " + members)
                            .Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                        if (++seen > 32) break;
                        var text = new StackPanel { Spacing = 5 };
                        text.Children.Add(Ui.Label("/" + item.Slug + "    " + item.Name, "section"));
                        if (item.Description.Length > 0) text.Children.Add(Ui.Label(item.Description, "muted"));
                        text.Children.Add(Ui.Label(members));
                        var actions = Ui.Row(Choose("Edit", "edit", item), Choose("Insert", "insert", item));
                        items.Children.Add(Ui.Columns(text, actions, "*,Auto"));
                    }
                    if (seen == 0) items.Children.Add(Ui.Label(entries.Count == 0 ?
                        "Create your first bundle from installed skills." : "No bundles match this search.", "muted"));
                    if (seen > 32) items.Children.Add(Ui.Label("Refine your search to see more bundles.", "muted"));
                }
                search.TextChanged += (_, _) => Filter();
                Filter();
                sheet.Actions.Children.Insert(0, Choose("New bundle", "new", style: "primary"));
                sheet.Actions.Children.Insert(0, Choose("Reload", "reload"));
                bool proceed = await sheet.OpenAsync(this, search, token);
                if (!Current()) return;
                if (!proceed || action == "insert")
                {
                    if (draft != null) await RestoreCommandDraftAsync(chat, draft.TrimStart());
                    if (proceed && selected != null && CanOpenSkillControls(chat, host) && !chat.DraftConflict)
                        InsertSkill(selected.Slug);
                    return;
                }
                notice = null;
                if (action == "reload")
                {
                    var result = host.Bundles.Reload();
                    notice = $"Reloaded {result.Total}. Added {result.Added.Count}, removed {result.Removed.Count}.";
                }
                else
                {
                    if (await EditBundleAsync(host, selected, Current, token) is { } result)
                    {
                        filter = "";
                        notice = result;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_host == host && !_closing) chat.Warning = Ui.Error(ex);
        }
        finally { chat.Submitting = false; }
    }

    private async Task<string?> EditBundleAsync(AgentHost host, SkillBundleInfo? item, Func<bool> current,
        CancellationToken token)
    {
        var sheet = new Sheet(item == null ? "New skill bundle" : "Edit skill bundle", "Review changes", 690, 695);
        var name = Ui.Input(item?.Name, "Bundle name");
        name.IsReadOnly = item != null;
        var summary = Ui.Input(item?.Description, "Short description");
        var members = Ui.Input(item == null ? "" : string.Join("\n", item.Skills), "Ordered skill names", 4);
        var instruction = Ui.Input(item?.Instruction, "Optional instruction", 3);
        var skills = new ComboBox
        {
            ItemsSource = host.Library.Skills.List().Select(s => s.Name).Order().ToArray(),
            PlaceholderText = "Choose an installed skill",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(skills, "Installed skills");
        var add = Ui.Button("Add skill", (_, _) =>
        {
            if (skills.SelectedItem is not string choice) return;
            members.Text = string.IsNullOrWhiteSpace(members.Text) ? choice : members.Text.TrimEnd() + "\n" + choice;
        }, "outline");
        sheet.Form.Children.Add(Ui.Field("Bundle name", name, "The name becomes a slash shortcut. Built-in commands are reserved."));
        sheet.Form.Children.Add(Ui.Field("Description", summary));
        sheet.Form.Children.Add(Ui.Field("Skills in order", members, "Enter one name per line, up to 16. You can use category/name."));
        sheet.Form.Children.Add(Ui.Columns(skills, add, "*,Auto"));
        sheet.Form.Children.Add(Ui.Field("Extra instructions", instruction));
        SkillBundleEdit? edit = null;
        if (item != null)
            sheet.Actions.Children.Insert(0, Ui.Button("Remove", (_, _) =>
            {
                try
                {
                    edit = host.Bundles.ReviewDelete(item.Slug);
                    sheet.Close(true);
                }
                catch (Exception ex) { sheet.Fail(ex); }
            }, "danger"));
        sheet.Save = () =>
        {
            var names = (members.Text ?? "").Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            edit = host.Bundles.ReviewSave(name.Text?.Trim() ?? "", names, summary.Text?.Trim() ?? "",
                instruction.Text?.Trim() ?? "", overwrite: item != null);
            return Task.CompletedTask;
        };
        if (!await sheet.OpenAsync(this, item == null ? name : members, token) || edit == null || !current()) return null;
        if (item != null && (edit.Before == null || item with { Skills = edit.Before.Skills } != edit.Before ||
            !item.Skills.SequenceEqual(edit.Before.Skills)))
            throw new InvalidOperationException("The selected bundle changed. Reopen /bundles to review it.");

        bool remove = edit.After == null;
        var confirmation = new Sheet(remove ? "Remove skill bundle?" : "Review skill bundle",
            remove ? "Remove bundle" : "Save bundle", 740, 630);
        confirmation.Form.Children.Add(Ui.Label($"{host.Profile.Name}   ·   skill-bundles/{edit.FileName}", "section"));
        confirmation.Form.Children.Add(Ui.Label(remove ? "This removes the shortcut. Its member skills stay installed." :
            "Saving this definition does not send a message or run any of the guides.", "muted"));
        string content = $"Before\n{edit.BeforeYaml ?? "(absent)"}\n\nAfter\n{edit.AfterYaml ?? "(removed)"}";
        ShowReviewText(confirmation, content, "Bundle definition", 16);
        if (!await confirmation.OpenAsync(this, confirmation.Cancel, token) || !current()) return null;
        await host.Bundles.ApplyAsync(edit, token);
        return remove ? $"Removed /{edit.Before!.Slug}. The member skills are unchanged." : $"Saved /{edit.After!.Slug}.";
    }
}

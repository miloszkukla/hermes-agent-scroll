using Avalonia.Automation;
using Avalonia.Controls;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Tools;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string CuratorQueueWarning = "Use /curator in an idle private chat on this device. Nothing was queued or sent.";
    private const string CuratorUsage = "Use /curator status, run [--dry-run], list-archived, pause, resume, pin NAME, unpin NAME, archive NAME, restore ARCHIVE_ID or recover.";

    private async Task CuratorAsync(ChatViewModel chat, string? draft = null)
    {
        if (chat.Submitting) return;
        var host = _host;
        if (!CanOpenSkillControls(chat, host) || chat.LocalQueue.Count != 0)
        {
            chat.Warning = CuratorQueueWarning;
            return;
        }
        var originalDraft = chat.Draft;
        var id = chat.Id;
        var token = _lifetime.Token;
        bool Current() => CanOpenSkillControls(chat, host) && chat.Id == id && chat.Draft == originalDraft &&
            !chat.DraftConflict && chat.LocalQueue.Count == 0 && !token.IsCancellationRequested;
        void RequireAccess()
        {
            if (!host.Settings.Allows(Toolset.Skills) || !host.Profile.Load().Allows(Toolset.Skills))
                throw new InvalidOperationException("Enable Skills to manage the curator in this profile.");
        }

        chat.Submitting = true;
        chat.Warning = null;
        try
        {
            RequireAccess();
            var fields = draft?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
            var verb = fields.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "";
            string? target = fields.ElementAtOrDefault(2);
            if (fields.Length > 3) throw new ArgumentException(CuratorUsage);
            if (verb is "" or "status" or "run" or "--dry-run" or "dry-run" or "list-archived")
            {
                if (target != null && (verb != "run" || target != "--dry-run")) throw new ArgumentException(CuratorUsage);
                await BrowseCuratorAsync(host, verb == "list-archived", Current, RequireAccess, token);
            }
            else
            {
                var action = verb switch
                {
                    "pause" => CuratorAction.Pause,
                    "resume" => CuratorAction.Resume,
                    "pin" => CuratorAction.Pin,
                    "unpin" => CuratorAction.Unpin,
                    "archive" => CuratorAction.Archive,
                    "restore" => CuratorAction.Restore,
                    "recover" => CuratorAction.Recover,
                    _ => throw new ArgumentException(CuratorUsage)
                };
                if (!await ReviewCuratorAsync(host, action, target, Current, RequireAccess, token)) return;
                if (Current()) chat.ShowNotice(CuratorNotice(action));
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

    private static string CuratorNotice(CuratorAction action) => action switch
    {
        CuratorAction.Pause => "Skill archiving paused. You can still restore guides.",
        CuratorAction.Resume => "Skill archiving resumed. Each move still needs your review.",
        CuratorAction.Pin => "Guide pinned. The curator will keep it in your library.",
        CuratorAction.Unpin => "Pin removed. The guide remains in your library.",
        CuratorAction.Archive => "Guide archived. Use /curator list-archived to restore it.",
        CuratorAction.Restore => "Guide restored to its original location.",
        CuratorAction.Recover => "Interrupted change resolved. No files moved during recovery.",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private async Task<bool> ReviewCuratorAsync(AgentHost host, CuratorAction action, string? target,
        Func<bool> current, Action requireAccess, CancellationToken token)
    {
        if (!current()) return false;
        requireAccess();
        return await Task.Run(async () =>
        {
            var review = host.Curator.Review(action, target, token);
            return await host.Curator.ApplyAsync(review, (request, ct) => OnDispatcherAsync(async () =>
            {
                if (!current()) return false;
                var sheet = new Sheet("Review curator change", action.ToString(), 735,
                    action is CuratorAction.Archive or CuratorAction.Restore ? 620 : 465);
                sheet.Form.Children.Add(Ui.Label($"PRIVATE   ·   {host.Profile.Name}   ·   {action}", "signal"));
                ShowReviewText(sheet, request.Details, "Curator change",
                    action is CuratorAction.Archive or CuratorAction.Restore ? 17 : 10);
                if (!await sheet.OpenAsync(this, sheet.Cancel, ct) || !current()) return false;
                requireAccess();
                return true;
            }, ct), token);
        }, token);
    }

    private async Task BrowseCuratorAsync(AgentHost host, bool archived, Func<bool> current,
        Action requireAccess, CancellationToken token)
    {
        string filter = "";
        string? notice = null;
        while (current())
        {
            requireAccess();
            var status = await Task.Run(() => host.Curator.Inspect(token), token);
            if (!current()) return;
            var sheet = new Sheet("Skill curator", null, 780, 670);
            string state = !status.Complete ? "CHECK NEEDED" : status.Paused ? "PAUSED" : "REVIEW ONLY";
            sheet.Form.Children.Add(Ui.Label($"{state}   ·   {host.Profile.Name}   ·   {status.Skills.Count} guides   ·   " +
                $"{status.Skills.Count(g => g.CanArchive)} ready to archive   ·   {status.Archives.Count} archived", "signal"));
            sheet.Form.Children.Add(Ui.Label("An agent-created guide is stale after 14 days of inactivity. At 30 days you can review it for archiving. No guide moves automatically.", "muted"));
            if (notice != null) sheet.Form.Children.Add(Ui.Label(notice));
            foreach (var issue in status.Issues.Take(3)) sheet.Form.Children.Add(Ui.Label(issue, "error"));
            var search = Ui.Input(filter, archived ? "Find a guide or archive ID" : "Find a guide or category");
            var list = new StackPanel { Spacing = 16 };
            CuratorAction? selection = null;
            string? target = null;
            Button SelectAction(CuratorAction action, string? name = null)
            {
                var button = Ui.Button(action.ToString(), (_, _) =>
                {
                    selection = action;
                    target = name;
                    sheet.Close(true);
                }, "outline");
                if (name != null) AutomationProperties.SetName(button, $"{action} {name}");
                return button;
            }
            var switchList = Ui.Button(archived ? "Show library" : "Show archives", (_, _) =>
            {
                archived = !archived;
                filter = "";
                sheet.Close(true);
            }, "outline");
            sheet.Form.Children.Add(Ui.Columns(search, switchList, "*,Auto"));
            sheet.Form.Children.Add(list);

            static string PathTitle(string? category, string name) => category == null ? name : category + "/" + name;
            void Filter()
            {
                filter = search.Text?.Trim() ?? "";
                list.Children.Clear();
                int seen = 0;
                if (archived)
                {
                    foreach (var item in status.Archives.OrderByDescending(row => row.ArchivedAt))
                    {
                        string name = PathTitle(item.Category, item.Name);
                        if (!(name + " " + item.Id).Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                        if (++seen > 32) break;
                        var text = new StackPanel { Spacing = 4 };
                        text.Children.Add(Ui.Label(name + $"   ·   {item.ArchivedAt.ToLocalTime():g}", "section"));
                        text.Children.Add(Ui.Label(item.Id, "muted"));
                        if (item.Blocker != null) text.Children.Add(Ui.Label(item.Blocker, "muted"));
                        list.Children.Add(item.CanRestore && status.Complete
                            ? Ui.Columns(text, SelectAction(CuratorAction.Restore, item.Id), "*,Auto") : text);
                    }
                }
                else
                {
                    foreach (var item in status.Skills.OrderByDescending(row => row.Recommendation).ThenBy(row => row.Name))
                    {
                        string name = PathTitle(item.Category, item.Name);
                        if (!name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                        if (++seen > 32) break;
                        string label = item.Pinned ? "Pinned" : item.Recommendation == CuratorRecommendation.Archive
                            ? "Inactive" : item.Recommendation.ToString();
                        var text = new StackPanel { Spacing = 4 };
                        text.Children.Add(Ui.Label($"{name}   ·   {label}", "section"));
                        if (item.LastActivity is { } time) text.Children.Add(Ui.Label($"Last activity   {time.ToLocalTime():g}", "muted"));
                        if (item.Blocker != null) text.Children.Add(Ui.Label(item.Blocker, "muted"));
                        var actions = Ui.Row();
                        if (status.Complete && item.CanPin)
                            actions.Children.Add(SelectAction(item.Pinned ? CuratorAction.Unpin : CuratorAction.Pin, name));
                        if (status.Complete && item.CanArchive) actions.Children.Add(SelectAction(CuratorAction.Archive, name));
                        list.Children.Add(Ui.Columns(text, actions, "*,Auto"));
                    }
                }
                if (seen == 0) list.Children.Add(Ui.Label(archived && filter.Length == 0 ?
                    "There are no archived guides." : "No matching guides.", "muted"));
                if (seen > 32) list.Children.Add(Ui.Label("Narrow your search to see more results.", "muted"));
            }
            search.TextChanged += (_, _) => Filter();
            Filter();
            sheet.Actions.Children.Insert(0, Ui.Button("Refresh", (_, _) => sheet.Close(true), "outline"));
            if (status.CanRecover) sheet.Actions.Children.Insert(0, SelectAction(CuratorAction.Recover));
            else if (status.Complete) sheet.Actions.Children.Insert(0, SelectAction(status.Paused ? CuratorAction.Resume : CuratorAction.Pause));
            if (!await sheet.OpenAsync(this, search, token) || !current()) return;
            notice = null;
            if (selection is not { } action) continue;
            if (await ReviewCuratorAsync(host, action, target, current, requireAccess, token))
                notice = CuratorNotice(action);
        }
    }
}

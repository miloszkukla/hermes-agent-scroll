using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Tools;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string BundleQueueWarning = "Use bundles directly in an idle private chat. Nothing was queued or sent.";
    private readonly ConditionalWeakTable<AgentHost, ConcurrentDictionary<string, byte>> _bundleNames = new();

    private static bool BundleControl(ReadOnlySpan<char> line) => Matches(line, "/bundles") || Matches(line, "/bundle");

    private IReadOnlyList<SkillBundleInfo> KnownBundles(AgentHost host)
    {
        var bundles = host.Bundles.List();
        var known = _bundleNames.GetOrCreateValue(host);
        foreach (var item in bundles) known.TryAdd(item.Slug, 0);
        return bundles;
    }

    private bool IsBundleShortcut(string text)
    {
        string line = text.TrimStart();
        if (!line.StartsWith('/') || line.StartsWith("//", StringComparison.Ordinal)) return false;
        string command = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0];
        if (command.Length is < 2 or > 65) return false;
        string slug = command[1..].ToLowerInvariant().Replace('_', '-');
        if (AgentHost.ReservedBundleCommands.Contains(slug)) return false;
        // A removed alias must not silently fall through to a skill with the same name.
        var known = _bundleNames.GetOrCreateValue(_host);
        if (known.ContainsKey(slug)) return true;
        if (_host.Bundles.ResolveCommand(command, out bool ambiguous) == null && !ambiguous) return false;
        known.TryAdd(slug, 0);
        return true;
    }

    private bool CanOpenSkillControls(ChatViewModel chat, AgentHost host) =>
        !_closing && !_checkingClose && _host == host && _current == chat && _gateway == null &&
        chat.HasComposer && !chat.Busy && !chat.Remote && !chat.IsGroup && !chat.RunsLocalModel && chat.CanPost;

    private async Task InvokeBundleAsync(ChatViewModel chat, string draft)
    {
        if (chat.Submitting) return;
        var host = _host;
        if (!CanOpenSkillControls(chat, host) || chat.LocalQueue.Count != 0)
        {
            chat.Warning = BundleQueueWarning;
            return;
        }
        if (chat.Files.Count != 0)
        {
            chat.Warning = "Remove the attachments to use this bundle. Your draft and files were kept.";
            return;
        }
        if (HoldNewWork(chat)) return;
        var token = _lifetime.Token;
        var id = chat.Id;
        var workspace = chat.Workspace;
        var model = chat.Model;
        bool Current() => CanOpenSkillControls(chat, host) && chat.Id == id && chat.Draft == draft &&
            chat.Model == model && chat.Workspace == workspace && chat.Files.Count == 0 &&
            chat.LocalQueue.Count == 0 && !chat.DraftConflict;
        if (!Current()) return;

        chat.Submitting = true;
        ReviewedWorkspaceInput? review;
        try
        {
            var fields = draft.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            var bundle = host.Bundles.ResolveCommand(fields[0], out bool ambiguous);
            if (ambiguous || bundle == null)
                throw new InvalidOperationException("This bundle is missing or ambiguous. Check /bundles and choose a unique alias.");
            var instruction = fields.ElementAtOrDefault(1) ?? "";
            review = await Task.Run(() => host.ReviewBundleAsync(id, bundle.Slug, instruction, workspace, model,
                (request, ct) => OnDispatcherAsync(async () =>
                {
                    if (!Current()) return false;
                    var sheet = new Sheet("Review skill bundle", "Send once", 770, 650);
                    sheet.Form.Children.Add(Ui.Label($"/{bundle.Slug}   ·   Check the selected guides and destination.", "signal"));
                    ShowReviewText(sheet, request.Details, "Bundle message", 19);
                    return await sheet.OpenAsync(this, sheet.Cancel, ct) && Current();
                }, ct), token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_host == host && !_closing) chat.Warning = Ui.Error(ex);
            return;
        }
        finally { chat.Submitting = false; }
        if (review == null || !Current() || HoldNewWork(chat) || !PrepareLocalChat(chat)) return;
        await RunLocalTurnsAsync(chat, new ChatMessage("user", review.Message), draft, workspaceInput: review);
    }
}

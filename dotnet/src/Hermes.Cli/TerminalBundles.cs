using Hermes.Application;
using Hermes.Tools;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string BundleRefusal =
        "Type skill bundle commands at the idle prompt of a private local chat. Nothing was sent or changed.";

    // Once offered as a bundle, a shortcut may not silently turn into a different skill
    // if another process removes or invalidates its definition while this terminal is open.
    private readonly HashSet<string> _seenBundles = new(StringComparer.OrdinalIgnoreCase);

    private void RememberBundle(SkillBundleInfo item) => _seenBundles.Add(item.Slug);

    private void SetBundleShortcuts(IReadOnlyList<SkillBundleInfo> items)
    {
        foreach (var item in items) RememberBundle(item);
        if (_editor != null)
            _editor.BundleShortcuts = items.Select(item => "/" + item.Slug).ToArray();
    }

    private bool IsBundleControl(string command)
    {
        if (!command.StartsWith('/') || command.Length is < 2 or > 65) return false;
        string slug = command[1..].Replace('_', '-');
        if (AgentHost.ReservedBundleCommands.Contains(slug, StringComparer.OrdinalIgnoreCase)) return false;
        if (_seenBundles.Contains(slug)) return true;
        var match = _host.Bundles.ResolveCommand(command, out bool ambiguous);
        if (match != null) RememberBundle(match);
        return match != null || ambiguous;
    }

    private void CheckBundleChat(Conversation chat)
    {
        if (!PrivateWriteTerminal || chat.Session != null &&
            _host.Store.Get(chat.Session.Id) is not { ApiManaged: false, Archived: false })
            throw new InvalidOperationException(BundleRefusal);
        CheckSkillAccess();
    }

    private void ChatBundles(Conversation chat, string argument)
    {
        CheckBundleChat(chat);
        var (action, name) = SplitCommand(argument);
        if (action == "show" ? name.Length == 0 : action is not ("" or "list" or "reload") || name.Length != 0)
            throw new ArgumentException("Use /bundles, /bundles show NAME or /bundles reload. Create and delete bundles in the local shell.");
        ShowBundles(action, name);
    }

    private void CheckBundleInput(Conversation chat)
    {
        CheckBundleChat(chat);
        _host.Pause.EnsureRunning();
        if (chat.Files.Count != 0 || !string.IsNullOrEmpty(chat.Skill))
            throw new InvalidOperationException("Send or detach pending files and use staged skills before invoking a bundle.");
        if (chat.Held != null || chat.ReferenceDraft != null || chat.Rewind != null ||
            chat.Session != null && chat.Parked.ContainsKey(chat.Session.Id))
            throw new InvalidOperationException("Resolve the pending /draft before invoking a bundle.");
        if (chat.Permit != null || chat.Session != null && _host.Store.QueuedInputs(chat.Session.Id).Count != 0)
            throw new InvalidOperationException("Resolve the pending queue before invoking a bundle.");
    }

    private async Task InvokeBundleAsync(Conversation chat, string command, string instruction, CancellationToken token)
    {
        CheckBundleInput(chat);
        var item = _host.Bundles.ResolveCommand(command) ??
            throw new InvalidOperationException("This bundle command is ambiguous or unavailable. Check /bundles.");
        var review = await _host.ReviewBundleAsync(chat.Session?.Id, item.Slug, instruction, chat.Workspace,
            chat.Model, ApproveTerminalSelectionAsync, token);
        if (review == null)
        {
            diagnostics.WriteLine("Bundle declined. No message was sent.");
            return;
        }

        // Send the approved snapshot directly. Never prefix, expand, store as a draft or
        // queue the reviewed guide text, even when dispatch pauses during the review.
        token.ThrowIfCancellationRequested();
        CheckBundleInput(chat);
        chat.Session ??= _host.CreateInteractiveChat(null, chat.Workspace, chat.Model);
        string id = chat.Session.Id;
        int code = await RunTurnAsync(id, chat.Model ?? chat.Session.Model ?? _host.Settings.Model,
            (callbacks, ct) => NativeTurnAsync(chat, id, review.Message, chat.Model, null,
                callbacks with { WorkspaceInput = review }, ct), chat.First, token);
        chat.First = false;
        // A separate /q typed during this reply can authorize ordinary follow-up text.
        if (code == 0 && chat.Permit != null) await DrainPrivateQueueAsync(chat, token);
        chat.Permit = null;
    }
}

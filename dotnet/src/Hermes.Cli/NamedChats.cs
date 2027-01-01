using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    // Files and loaded skill text are held by this terminal only. An explicit /draft restores
    // them on their original route. They are never carried to the selected destination.
    private sealed record StagedInput(ChatAttachment[] Files, string? Skill, string? Workspace, string Model,
        string Endpoint, string Protocol, string KeyVariable)
    {
        internal long Size => Files.Sum(file => (long)file.DataBase64.Length) + (Skill?.Length ?? 0);
    }

    private StagedInput? PrepareDeparture(Conversation chat)
    {
        if (chat.ReferenceDraft != null || chat.Held != null || chat.Rewind != null)
            throw new InvalidOperationException("Resolve the pending /draft before changing chats.");
        if (StagedItems(chat) == null) return null;
        if (chat.Session == null)
            throw new InvalidOperationException("Send or detach pending files first, or use /title NAME to keep them in this chat.");
        if (chat.Parked.ContainsKey(chat.Session.Id))
            throw new InvalidOperationException("Resolve both the current attachments and the parked /draft before changing chats.");
        var route = _host.ReviewProvider(chat.Session.Id);
        var stage = new StagedInput(chat.Files.ToArray(), chat.Skill, chat.Workspace,
            chat.Model ?? chat.Session.Model ?? _host.Settings.Model, route.Endpoint, route.Protocol, route.KeyVariable);
        if (chat.Parked.Count >= 8 || chat.Parked.Values.Sum(item => item.Size) + stage.Size > 32L * 1024 * 1024)
            throw new InvalidOperationException("This terminal is holding too many pending items. Resolve a parked /draft first.");
        return stage;
    }

    private void SelectChat(Conversation chat, SessionInfo? session, StagedInput? stage, bool inheritStyle = false)
    {
        if (stage != null)
        {
            chat.Parked.Add(chat.Session!.Id, stage);
            diagnostics.WriteLine($"Kept staged files or skills in this terminal for {chat.Session.Id}. Resume it and use /draft to restore them.");
        }
        chat.SwitchTo(session, inheritStyle);
        chat.Skill = null;
        chat.Files.Clear();
        if (session == null) return;
        History(session);
        if (chat.Parked.ContainsKey(session.Id))
            diagnostics.WriteLine("This chat has parked files or skills. Use /draft to restore them or /draft discard to forget them.");
        if (_host.Store.QueuedInputs(session.Id).Count > 0)
            diagnostics.WriteLine("This chat has queued work. Use /q to review it.");
    }

    private void RestoreStage(Conversation chat, bool discard)
    {
        if (chat.Session is not { } session || !chat.Parked.TryGetValue(session.Id, out var saved))
            throw new InvalidOperationException("There are no parked files or skills in this chat.");
        if (discard)
        {
            chat.Parked.Remove(session.Id);
            diagnostics.WriteLine("Discarded the parked files and skills.");
            return;
        }
        if (StagedItems(chat) != null)
            throw new InvalidOperationException("Resolve the currently staged input before restoring the parked one.");
        var current = _host.Sessions.Capture(session.Id);
        var route = _host.ReviewProvider(session.Id);
        if (route.NeedsConfirmation || route.Endpoint != saved.Endpoint || route.Protocol != saved.Protocol ||
            route.KeyVariable != saved.KeyVariable || current.Workspace != saved.Workspace ||
            (chat.Model ?? current.Model ?? _host.Settings.Model) != saved.Model)
            throw new InvalidOperationException("The selected model, provider or workspace changed. The parked items were not restored.");
        chat.Files.AddRange(saved.Files);
        chat.Skill = saved.Skill;
        chat.Parked.Remove(session.Id);
        diagnostics.WriteLine(StagedItems(chat));
    }

    private SessionInfo StartPrivateChat(string selector, string? model, CancellationToken token)
    {
        var sessions = _host.Sessions;
        if (_args.Has("create-if-missing"))
            return sessions.OpenOrCreate(selector, ChatWorkspace(), model);
        if (selector == "latest" && (!_args.Has("continue") || _args.ContinueLatest))
        {
            string? scope = _args.Has("workspace") || _args.Has("project") ? ChatWorkspace() : null;
            return sessions.Open(sessions.ResolveLatest(scope, token));
        }
        if (_args.Has("continue")) return sessions.Open(sessions.ResolveTitle(selector));
        if (_host.Store.Get(selector) is { } exact)
            return sessions.Open(sessions.Capture(RequirePrivate(exact).Id));
        if (selector.Trim(' ', '"', '\'', '<', '>', '[', ']').All(char.IsAsciiDigit))
            return sessions.Open(sessions.ResolveId(selector));
        return sessions.Open(sessions.Resolve(selector));
    }

    private async Task ResumeChatAsync(Conversation chat, string action, string argument, CancellationToken token)
    {
        var request = ResumeRequest.Parse(action, argument);
        var sessions = _host.Sessions;
        SessionChoice? choice;
        if (request.Target is { } target)
        {
            if (_host.Store.Get(target) is { } exact) choice = sessions.Capture(RequirePrivate(exact).Id);
            else if (target.All(char.IsAsciiDigit) || request.Wrapped && target.Equals("latest", StringComparison.OrdinalIgnoreCase))
                choice = sessions.ResolveTitle(target);
            else choice = sessions.Resolve(target);
        }
        else
        {
            int offset = 0;
            choice = await PickChatAsync<SessionChoice>(request, "Private chats", () =>
            {
                var items = sessions.Browse(request.Search ?? "", PageSize + 1, offset, token);
                offset += PageSize;
                var rows = items.Take(PageSize).Select(item => new ChatOption<SessionChoice>(item, item.Id, item.Title,
                    item.UpdatedAt, item.MessageCount, item.Model, item.Pinned)).ToArray();
                return Task.FromResult(new ChatPage<SessionChoice>(rows, items.Count > PageSize));
            }, token);
        }
        if (choice == null) return;
        var selected = sessions.Open(choice);
        if (selected.Id == chat.Session?.Id)
        {
            diagnostics.WriteLine($"Already in session {selected.Id}.");
            return;
        }
        var pending = PrepareDeparture(chat);
        SelectChat(chat, selected, pending);
        chat.SelectedWorkspace = true;
        chat.Model = _args.Get("model");
        diagnostics.WriteLine("Resumed session " + selected.Id);
    }

    private void TitleChat(Conversation chat, string argument)
    {
        var sessions = _host.Sessions;
        if (argument.Length == 0)
        {
            if (chat.Session == null)
            {
                output.WriteLine("New chat. Set a name with /title NAME.");
                return;
            }
        }
        else
        {
            chat.Session = chat.Session == null ? sessions.New(argument, chat.Workspace, chat.Model) :
                sessions.Rename(sessions.Capture(chat.Session.Id), argument);
        }
        var current = sessions.Capture(chat.Session.Id);
        output.WriteLine($"{current.Id}   {TerminalText.Visible(current.Title, TerminalSecrets(), 256)}");
    }
}

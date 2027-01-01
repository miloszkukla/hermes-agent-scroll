using Hermes.Application;
using Hermes.Context;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string BrowserRefusal =
        "Type /browser at an attended private terminal without --yes. Nothing was sent or changed.";
    private const string ReaderOnly =
        "The public reader accepts direct text only. Use /browser disconnect before other work.";

    internal static void GuardBrowserControl(string text)
    {
        if (ControlReason(text, null) == BrowserRefusal) throw new ArgumentException(BrowserRefusal);
    }

    private static void CheckReaderControl(string text)
    {
        var (action, _) = SplitCommand(text);
        if (action is "/browser" or "/quit" or "/exit" or "/help" or "/?" or "/profile" or "/usage" or
            "/history" or "/status" or "/context" or "/ctx" or "/debug" or "/version" or "/v" or "/pause" or
            "/stop" or "/new" or "/reset" or "/resume" or "/agents" or "/tasks" or "/redraw")
            return;
        throw new InvalidOperationException(ReaderOnly);
    }

    private bool BrowserControl(Conversation chat, string argument)
    {
        BrowserAction action;
        try { action = BrowserCommand.Parse(argument); }
        catch (ArgumentException) { return false; }
        if (action == BrowserAction.Connect) return false;
        if (action == BrowserAction.Disconnect) chat.DisconnectReader();
        diagnostics.WriteLine(Clean(chat.Browser?.Status ?? BrowserCommand.Disconnected));
        return true;
    }

    private bool ReaderReady(Conversation chat) =>
        chat.Files.Count == 0 && string.IsNullOrEmpty(chat.Skill) && chat.Permit == null && chat.Held == null && chat.Reasoning == null &&
        chat.ReferenceDraft == null && chat.Rewind == null && chat.Mixture == null && chat.Live == null && chat.Fast == null &&
        (chat.Session == null || !chat.Parked.ContainsKey(chat.Session.Id) && !chat.BusyDrafts.ContainsKey(chat.Session.Id) &&
            _host.Store.QueuedInputs(chat.Session.Id).Count == 0);

    private async Task BrowserAsync(Conversation chat, string line, string argument, CancellationToken token)
    {
        if (!PrivateWriteTerminal || _editor?.Recalled == true || ReferenceEquals(input, Console.In) && _editor == null ||
            line.Any(char.IsControl) || _args.Has("yes") || _args.Json || _args.StreamJson)
            throw new InvalidOperationException(BrowserRefusal);
        if (BrowserControl(chat, argument)) return;
        if (BrowserCommand.Parse(argument) != BrowserAction.Connect) throw new ArgumentException(BrowserCommand.Usage);
        if (chat.Browser != null)
        {
            diagnostics.WriteLine(Clean(chat.Browser.Status));
            return;
        }
        if (chat.Reasoning != null)
            throw new InvalidOperationException("Use /reasoning reset before connecting the public reader.");
        if (!ReaderReady(chat))
            throw new InvalidOperationException("Finish pending work, detach files and turn off fast mode before using /browser connect.");

        chat.Browser = await _host.ConnectBrowserAsync(chat.Session?.Id, chat.Workspace, chat.Model,
            ApproveTerminalSelectionAsync, token);
        diagnostics.WriteLine(chat.Browser == null ? "Reader connection declined." : Clean(chat.Browser.Status));
    }

    private BrowserConnection? DirectBrowser(Conversation chat, string? question, bool typed)
    {
        if (chat.Browser is not { } browser) return null;
        if (!typed || !PrivateWriteTerminal || _editor?.Recalled == true || !ReaderReady(chat) ||
            string.IsNullOrWhiteSpace(question) || question.TrimStart().StartsWith('/') ||
            WorkspaceReferences.HasReferences(question) || AttachedContext.IsExpanded(question))
            throw new InvalidOperationException(ReaderOnly);
        _host.Pause.EnsureRunning();
        return browser;
    }
}

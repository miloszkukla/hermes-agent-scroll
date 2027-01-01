using Hermes.Core;
using Hermes.Messaging;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string PlatformRefusal =
        "Use /platforms at the idle private terminal to review messaging reconnects. Nothing was sent or changed.";

    private async Task<int> PlatformsAsync(CancellationToken token, Conversation? chat = null, string? argument = null)
    {
        if (chat == null && _args.Keys.Any(key => key is not ("home" or "profile" or "json" or "format" or "yes")))
            throw new ArgumentException(PlatformRefusal);
        var command = PlatformControls.Parse(argument ?? _args.Join(1));
        var id = chat?.Session?.Id;
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (chat == null)
            {
                if (command.Pause != null && (!LocalTerminal || _args.Json))
                    throw new InvalidOperationException(PlatformRefusal);
                return;
            }
            if (!PrivateWriteTerminal || ReferenceEquals(input, Console.In) && _editor == null ||
                chat.Permit != null || id != chat.Session?.Id || id != null &&
                (_host.Store.Get(id) is not { ApiManaged: false, Archived: false } ||
                 _host.ChatInUse(id) || _host.Store.QueuedInputs(id).Count != 0))
                throw new InvalidOperationException(PlatformRefusal);
        }

        Check();
        var controls = _host.Platforms;
        var snapshot = controls.Read(token);
        if (command.Pause is { } pause)
        {
            var row = snapshot.Platforms.SingleOrDefault(p => p.Name == command.Name);
            if (row == null || !(pause ? row.CanPause : row.CanResume))
                throw new InvalidOperationException(pause
                    ? "Only a platform waiting to reconnect can be paused. Check /platforms."
                    : "Only a paused platform can be resumed. Check /platforms.");
            var approval = new ApprovalRequest(pause ? "pause_platform" : "resume_platform",
                pause ? "Pause new reconnect attempts for this run?" : "Request an immediate reconnect?",
                row.Description + "\nOther platforms and work already in progress will continue.");
            if (!await ApproveTerminalSelectionAsync(approval, token))
            {
                diagnostics.WriteLine("Declined. No reconnect settings changed.");
                return 0;
            }
            Check();
            snapshot = controls.Apply(row, pause, token);
        }

        if (chat == null) return Print(snapshot, snapshot.Summary);
        diagnostics.WriteLine(snapshot.Summary);
        return 0;
    }
}

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string RetentionRefusal =
        "Type /autoprune at the idle prompt of a private local chat. Nothing was sent or changed.";
    private const string RetentionUsage =
        "Use autoprune status to inspect this profile, or review autoprune on, off or later in a terminal.";

    private async Task<int> AutopruneAsync(CancellationToken token, Conversation? chat = null, string? arguments = null)
    {
        string action = chat == null ? _args.Action : arguments!.Trim().ToLowerInvariant();
        if (chat == null && _args.At(2) != null ||
            action is not ("" or "status" or "on" or "enable" or "yes" or "off" or "disable" or "no" or "later" or "snooze"))
            throw new ArgumentException(RetentionUsage);
        bool status = action is "" or "status";
        if (chat == null)
        {
            foreach (var key in _args.Keys)
            {
                if (key is "home" or "profile" or "yes") continue;
                if (status && key is "json" or "format") continue;
                throw new ArgumentException($"Unsupported autoprune option --{key}.");
            }
            if (_args.Get("format") is not (null or "text" or "json") || _args.Has("json") && _args.Get("format") == "text")
                throw new ArgumentException("Choose text or JSON for an autoprune status report.");
            if (!status && LocalTerminal) UseEditor();
        }

        void CheckCaller()
        {
            token.ThrowIfCancellationRequested();
            if (chat == null && status) return;
            if (!LocalTerminal || ReferenceEquals(input, Console.In) && _editor == null)
                throw new ArgumentException("Use an interactive terminal with paste protection to review automatic deletion.");
            if (chat == null) return;
            if (!PrivateWriteTerminal || chat.Session is { } current &&
                (_host.Store.Get(current.Id) is not { ApiManaged: false, Archived: false } || _host.ChatInUse(current.Id)))
                throw new InvalidOperationException(RetentionRefusal);
            if (!status && (chat.Permit != null || chat.Session != null && _host.Store.QueuedInputs(chat.Session.Id).Count != 0))
                throw new InvalidOperationException("Resolve the pending queue before changing automatic deletion.");
        }

        CheckCaller();
        var retention = _host.Retention;
        string heading = $"History retention   •   {_host.Profile.Name}";
        if (status)
        {
            var current = retention.Status(token);
            return Print(current, heading + "\n" + current.Summary);
        }

        var review = retention.Review(action, token);
        diagnostics.WriteLine("\n" + Clean(heading));
        PrintTerminalPreview(review.Details);
        // Flush the complete policy before accepting a new keystroke. --yes never answers this question.
        DiscardTerminalInput(token);
        if (!await ConfirmOnceAsync($"Save {review.Choice} for this profile?", token))
        {
            diagnostics.WriteLine("Retention choice declined. No setting changed.");
            return 1;
        }
        CheckCaller();
        var saved = retention.Apply(review, token);
        return Print(saved, heading + "\n" + saved.Summary);
    }
}

using System.Text;
using Hermes.Tools;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string CuratorRefusal =
        "Type curator commands at the idle prompt of a private local chat. Nothing was sent or changed.";
    private const string CuratorUsage =
        "Use curator status, run [--dry-run], dry-run, list-archived, pause, resume, pin NAME, unpin NAME, archive NAME, restore ARCHIVE_ID or recover.";

    private async Task<int> CuratorAsync(CancellationToken token, Conversation? chat = null, string? arguments = null)
    {
        void CheckAccess()
        {
            token.ThrowIfCancellationRequested();
            if (chat != null && (!PrivateWriteTerminal || chat.Session != null &&
                _host.Store.Get(chat.Session.Id) is not { ApiManaged: false, Archived: false }))
                throw new InvalidOperationException(CuratorRefusal);
            CheckSkillAccess();
        }

        CheckAccess();
        var (action, target) = chat == null ? (_args.Action, _args.At(2) ?? "") : SplitCommand(arguments!);
        if (chat == null)
        {
            if (_args.At(3) != null) throw new ArgumentException(CuratorUsage);
            foreach (var key in _args.Keys)
            {
                if (key is "home" or "profile" or "yes") continue;
                if (key == "dry-run" && action is "" or "run") continue;
                if (key is "json" or "format" && action is "" or "status" or "run" or "dry-run" or "list-archived") continue;
                throw new ArgumentException($"Unsupported curator option --{key}.");
            }
            if (_args.Get("format") is not (null or "text" or "json"))
                throw new ArgumentException("Choose text or JSON for a curator report.");
            if (_args.Has("dry-run")) action = "dry-run";
        }
        else if (action == "run" && target == "--dry-run")
            (action, target) = ("dry-run", "");

        if (action is "" or "status" or "run" or "dry-run" or "list-archived")
        {
            if (target.Length != 0) throw new ArgumentException(CuratorUsage);
            return CuratorReport(action, _host.Curator.Inspect(token));
        }

        var operation = action switch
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
        bool targeted = action is "pin" or "unpin" or "archive" or "restore";
        if (targeted != (target.Length != 0) || target.Any(char.IsWhiteSpace))
            throw new ArgumentException(CuratorUsage);
        if (!LocalTerminal)
            throw new ArgumentException("Curator changes require an interactive terminal for individual review.");
        if (chat == null) UseEditor();

        var curator = _host.Curator;
        var review = curator.Review(operation, targeted ? target : null, token);
        bool applied = await curator.ApplyAsync(review, async (request, cancellation) =>
        {
            diagnostics.WriteLine(Clean($"Profile   {_host.Profile.Name}"));
            if (!await ApproveTerminalSelectionAsync(request, cancellation)) return false;
            CheckAccess();
            return true;
        }, token);
        if (!applied)
        {
            diagnostics.WriteLine("Curator change declined.");
            return 1;
        }
        output.WriteLine(Clean($"Curator applied {action}{(targeted ? " " + target : "")}."));
        return 0;
    }

    private int CuratorReport(string action, CuratorStatus status)
    {
        var skills = status.Skills;
        var text = new StringBuilder($"Skill curator   •   {_host.Profile.Name}   •   {(status.Paused ? "paused" : "active")}");
        if (!status.Complete) text.Append("\nIncomplete inspection. Some skills or archives may be absent.");
        foreach (var issue in status.Issues) text.Append("\n  ").Append(issue);
        if (status.CanRecover) text.Append("\nInterrupted move. Use curator recover to review the recorded state.");
        if (action == "list-archived")
        {
            text.Append($"\nArchived skills   {status.Archives.Count}");
            foreach (var entry in status.Archives)
            {
                text.Append($"\n  {entry.Id}   {Name(entry.Category, entry.Name)}   {entry.ArchivedAt:u}");
                if (!entry.CanRestore) text.Append("   ").Append(entry.Blocker ?? "Restore unavailable");
            }
            if (status.Archives.Count != 0) text.Append("\nUse curator restore ARCHIVE_ID with the full ID.");
            return Print(new { status.Paused, status.Complete, status.Archives, status.Issues, status.CanRecover }, text.ToString());
        }

        text.Append($"\n{skills.Count} skills   •   {skills.Count(s => s.Pinned)} pinned   •   " +
            $"{skills.Count(s => s.Recommendation == CuratorRecommendation.Stale)} stale   •   " +
            $"{skills.Count(s => s.CanArchive)} eligible to archive   •   {status.Archives.Count} archived");
        if (action is "run" or "dry-run")
        {
            text.Append("\nReview only. No skills were changed.");
            foreach (var skill in skills)
            {
                text.Append($"\n  {Name(skill.Category, skill.Name)}   {skill.Recommendation}");
                if (skill.Pinned) text.Append("   pinned");
                if (skill.LastActivity != null) text.Append($"   {skill.LastActivity:u}");
                if (skill.Blocker != null) text.Append("   ").Append(skill.Blocker);
            }
        }
        else text.Append("\nUse curator run --dry-run to inspect each recommendation.");
        return Print(status, text.ToString());

        static string Name(string? category, string name) => string.IsNullOrEmpty(category) ? name : category + "/" + name;
    }
}

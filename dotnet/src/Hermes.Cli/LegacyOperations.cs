namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task<int> RecoverLegacyAsync(int offset, CancellationToken token)
    {
        string action = _args.At(offset) ?? "status";
        if (action is not ("status" or "interrupt") || _args.At(offset + 1) != null ||
            _args.Keys.Any(key => key is not ("home" or "profile" or "yes" or "json" or "format")) ||
            _args.Get("format") is not (null or "json"))
            throw new ArgumentException("Use sessions recover-legacy [status] [--json] or sessions recover-legacy interrupt.");
        if (action == "interrupt" && !LocalTerminal)
            throw new ArgumentException("Legacy recovery requires an interactive local terminal. Check status with sessions recover-legacy --json.");
        token.ThrowIfCancellationRequested();
        var review = _host.Store.ReviewLegacyOperations();
        string profile = _host.Profile.Name;
        string details = $"Profile   {profile}\nLegacy workers   {review.Workers}\nSide jobs   {review.SideJobs}\n" +
            $"Execution slots   {review.ExecutionSlots}\nLibrary edits   {review.LibraryClaims}\n" +
            "Counts are records. A side job can also hold an execution slot.";
        if (action == "status" || review.Total == 0)
        {
            string note = review.Total == 0 ? "No legacy operations need recovery." :
                "After all older clients exit, use sessions recover-legacy interrupt to review recovery.";
            return Print(new { profile, review.Workers, review.SideJobs, review.ExecutionSlots, review.LibraryClaims, review.Total },
                details + "\n" + note);
        }

        string warning = details + "\n\nClose every older Hermes .NET client using this profile before continuing. " +
            "This marks the listed work as interrupted and releases legacy slots. " +
            "It cannot stop a live process, replay work or undo file edits. Check files before retrying.";
        if (!await ApproveTerminalSelectionAsync(new("sessions recover-legacy",
            "Have all older clients exited, and should Hermes interrupt these records?", warning), token))
            throw new InvalidOperationException("No legacy records were changed.");
        token.ThrowIfCancellationRequested();
        int count = _host.Store.InterruptLegacyOperations(review);
        output.WriteLine($"Recovered {count} legacy record(s). No work was replayed.");
        return 0;
    }
}

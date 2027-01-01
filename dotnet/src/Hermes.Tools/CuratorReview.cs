using Hermes.Core;

namespace Hermes.Tools;

public sealed partial class SkillCurator
{
    private CuratorReview Prepare(Snapshot scan, CuratorAction action, string? target, string? id)
    {
        if (scan.Status.CanRecover != (action == CuratorAction.Recover))
            throw new InvalidOperationException(scan.Status.CanRecover ? Interrupted : "There is no interrupted move to settle.");
        var title = action.ToString();
        string details;
        switch (action)
        {
            case CuratorAction.Pause:
            case CuratorAction.Resume:
                if ((action == CuratorAction.Pause) == scan.Policy.Paused)
                    throw new InvalidOperationException("The curator already has that setting.");
                details = action == CuratorAction.Pause
                    ? "Prevent curator archives in this profile. Inspection and reviewed restore remain available."
                    : "Allow individual archive reviews in this profile. No automatic actions will start.";
                break;
            case CuratorAction.Pin:
            case CuratorAction.Unpin:
            case CuratorAction.Archive:
                var row = Selected(scan, target);
                string source = SkillPath(row.Name, row.Category);
                if (action == CuratorAction.Archive)
                {
                    if (!row.CanArchive || id == null || LibraryIdentity.Exists(_profile.Resolve(Archives + "/" + id)))
                        throw new InvalidOperationException(row.Blocker ?? "Only guides inactive for at least 30 days can be archived.");
                    details = $"Last activity   {row.LastActivity:O}\n" +
                        Describe(source, Archives + "/" + id, scan.Packages[source]);
                }
                else
                {
                    if (!row.CanPin || row.Pinned == (action == CuratorAction.Pin))
                        throw new InvalidOperationException("This guide cannot change its pin in the current policy.");
                    details = $"{title} {source} in this profile's curator policy. This does not change the guide or its usage.";
                }
                break;
            case CuratorAction.Restore:
                var archive = scan.Status.Archives.SingleOrDefault(a => a.Id == target)
                    ?? throw new InvalidOperationException("Choose the full ID of an existing curator archive.");
                if (!archive.CanRestore) throw new InvalidOperationException(archive.Blocker);
                var item = scan.Policy.Receipts.Single(x => x.Id == target);
                details = $"Archived   {item.ArchivedAt:O}\n" + Describe(item.Stored, item.Active, scan.Packages[item.Stored]);
                break;
            case CuratorAction.Recover:
                var move = scan.Policy.Pending!;
                string outcome = scan.Moved ? "Record the completed move." : "Clear the unused receipt.";
                var package = scan.Packages[scan.Moved ? move.Destination : move.Source];
                details = $"From   {move.Source}\nTo   {move.Destination}\nPackage   {package.Digest}\n" +
                    $"{outcome} This only settles the policy record. It will never move files.";
                break;
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }
        var approval = new ApprovalRequest("curator_" + title.ToLowerInvariant(), $"Curator · {title} for this profile?",
            $"{details}\n\nPolicy   {PolicyFile}");
        return new(this, action, target, approval, scan.Revision, id);
    }

    private static CuratorSkill Selected(Snapshot scan, string? target) =>
        scan.Status.Skills.SingleOrDefault(s => s.Name == target || s.Category != null && s.Category + "/" + s.Name == target)
        ?? throw new InvalidOperationException("Choose an exact skill name, optionally preceded by its category.");

    private static string Describe(string source, string destination, CuratorPackage package) =>
        $"Move the entire guide without overwriting an existing path.\nFrom   {source}\nTo   {destination}\n" +
        $"Package   {package.Digest}\n\nFolders and files with byte sizes and SHA-256\n{package.Manifest}";
}

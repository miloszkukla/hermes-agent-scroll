namespace Hermes.Tools;

public sealed partial class SkillCurator
{
    private sealed record Snapshot(Policy Policy, string? StateRevision, string? Folder, string? ArchiveFolder,
        string Sources, CuratorStatus Status, Dictionary<string, CuratorPackage> Packages,
        Dictionary<string, Activity> Activity, bool Moved)
    {
        internal string Revision => Digest(new { StateRevision, Folder, ArchiveFolder, Sources, Moved });
    }

    private Snapshot Read(CancellationToken token, bool initializing = false)
    {
        token.ThrowIfCancellationRequested();
        FileAccessPolicy.RejectLinkedAncestors(_profile.Root);
        string root = Folder(_profile, ".") ?? throw new InvalidDataException();
        var now = _clock.GetUtcNow();
        var secrets = _knownSecrets?.Invoke().Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal).ToArray() ?? [];
        var budget = new Budget();
        var (policy, stateRevision) = State(now, secrets);
        string? storage = Folder(_profile, Storage);
        string? archives = Folder(_profile, Archives);
        // A missing policy in an existing curator directory could conceal operator pins.
        // Only the first atomic publication may observe its own newly created empty folder.
        if (stateRevision == null && storage != null && !initializing) throw new InvalidDataException();
        var (usage, usageRevision) = Usage();
        var (members, bundleRevision) = _bundles.CuratorBundles(secrets);
        var referenced = members.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var guides = Guides(_profile, "skills", false, secrets, budget, token);
        var packaged = Guides(SkillCatalog.CuratorBuiltIns, ".", true, secrets, budget, token);
        var packages = new Dictionary<string, CuratorPackage>(StringComparer.Ordinal);
        var activity = new Dictionary<string, Activity>(StringComparer.Ordinal);
        var skills = new List<CuratorSkill>();
        var archiveRows = new List<CuratorArchive>();

        Activity Facts(string name)
        {
            if (!activity.TryGetValue(name, out var facts))
            {
                usage.TryGetProperty(name, out var row);
                activity[name] = facts = Evidence(row, now);
            }
            return facts;
        }

        string? Blocker(string name)
        {
            if (packaged.ContainsKey(name)) return "Packaged guides and their overrides are protected.";
            if (referenced.Contains(name)) return "Referenced by a skill bundle.";
            return Facts(name).Blocker;
        }

        CuratorPackage Package(string path, string name, string? category)
        {
            if (!packages.TryGetValue(path, out var value))
                packages[path] = value = _skills.CuratorManifest(path, name, category, secrets, budget, token);
            return value;
        }

        bool moved = false;
        var current = policy;
        if (policy.Pending is { } pending)
        {
            var item = pending.Item;
            moved = LibraryIdentity.Exists(_profile.Resolve(pending.Destination));
            if (moved == LibraryIdentity.Exists(_profile.Resolve(pending.Source)) || Blocker(item.Name) != null ||
                LibraryIdentity.Exists(_profile.Resolve(Parent(item.Active) + "/SKILL.md")) ||
                Facts(item.Name).Identity != item.Usage || archives != item.ArchiveParent ||
                Folder(_profile, Parent(item.Active)) != item.OriginalParent ||
                Package(moved ? pending.Destination : pending.Source, item.Name, item.Category).Digest != item.Package)
                throw Changed();
            bool active = moved == pending.Restore;
            if (guides.TryGetValue(item.Name, out var found) != active || active && found!.Category != item.Category)
                throw Changed();
            current = policy.Settle(moved);
        }

        var live = current.Receipts.Where(r => r.RestoredAt == null).ToDictionary(r => r.Name, StringComparer.Ordinal);
        var expected = live.Values.Select(x => x.Id).Order(StringComparer.Ordinal);
        string[] entries = archives == null ? [] : Directory.EnumerateFileSystemEntries(_profile.Resolve(Archives))
            .Take(MaxReceipts + 1).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal).ToArray();
        if (!entries.SequenceEqual(expected)) throw new InvalidDataException();
        bool frozen = policy.Pending != null;
        foreach (var guide in guides.Values.Concat(packaged.Values.Where(g => !guides.ContainsKey(g.Name)))
            .OrderBy(g => g.Name, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            string name = guide.Name;
            var facts = Facts(name);
            bool pinned = policy.Pins.Contains(name);
            string? blocker = Blocker(name);
            if (live.ContainsKey(name)) blocker = "An archive already owns this name.";
            bool canPin = !frozen && blocker == null;
            if (pinned) blocker = "Pinned by the operator.";
            DateTimeOffset? seen = facts.Last;
            foreach (var record in current.Receipts)
                if (record.Name == name && record.RestoredAt > seen) seen = record.RestoredAt;
            var recommendation = blocker != null ? CuratorRecommendation.Protected :
                seen <= now.AddDays(-30) ? CuratorRecommendation.Archive :
                seen <= now.AddDays(-14) ? CuratorRecommendation.Stale : CuratorRecommendation.Active;
            if (frozen) blocker = Interrupted;
            else if (policy.Paused) blocker ??= "Archiving is paused.";
            else if (current.Receipts.Length >= MaxReceipts) blocker ??= "The curator receipt limit was reached.";
            bool archive = blocker == null && recommendation == CuratorRecommendation.Archive;
            if (recommendation == CuratorRecommendation.Archive) Package(SkillPath(name, guide.Category), name, guide.Category);
            skills.Add(new(name, guide.Category, recommendation, seen, pinned || facts.Pin, canPin, archive, blocker));
        }
        foreach (var item in live.Values.OrderByDescending(x => x.ArchivedAt).ThenBy(x => x.Id, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var package = Package(item.Stored, item.Name, item.Category);
            string? blocker = frozen ? Interrupted : Blocker(item.Name);
            if (guides.ContainsKey(item.Name) || LibraryIdentity.Exists(_profile.Resolve(item.Active)) ||
                LibraryIdentity.Exists(_profile.Resolve(Parent(item.Active) + "/SKILL.md")))
                blocker = "The original name, category or skill path is occupied.";
            if (archives != item.ArchiveParent || Folder(_profile, Parent(item.Active)) != item.OriginalParent ||
                package.Digest != item.Package || Facts(item.Name).Identity != item.Usage)
                blocker = "The archive, original category or usage record changed.";
            archiveRows.Add(new(item.Id, item.Name, item.Category, item.ArchivedAt, blocker == null, blocker));
        }

        if (Folder(_profile, ".") != root || Folder(_profile, Storage) != storage || Folder(_profile, Archives) != archives ||
            State(now, secrets).Revision != stateRevision) throw Changed();
        var sources = Digest(new
        {
            root, skills = Folder(_profile, "skills"), bundles = Folder(_profile, "skill-bundles"), usageRevision, bundleRevision,
            secrets = Digest(secrets), guides = guides.OrderBy(p => p.Key, StringComparer.Ordinal),
            packaged = packaged.OrderBy(p => p.Key, StringComparer.Ordinal),
            packages = packages.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { p.Key, p.Value.Digest })
        });
        var status = new CuratorStatus(policy.Paused, !frozen, skills.AsReadOnly(), archiveRows.AsReadOnly(),
            frozen ? [Interrupted] : [], frozen);
        return new(policy, stateRevision, storage, archives, sources, status, packages, activity, moved);
    }
}

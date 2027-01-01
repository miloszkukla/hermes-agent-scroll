using System.Text;
using Hermes.Context;
using Hermes.Core;
using static Hermes.Tools.GitSource;

namespace Hermes.Tools;

internal sealed partial class WorktreeRegistry : IDisposable
{
    internal sealed record Entry(WorktreeInfo Info, FileAccessPolicy Admin, GitSource Data, GitCatalog Catalog);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly CancellationTokenSource _budget;
    private readonly CancellationToken _caller;
    private readonly Func<string[]> _currentSecrets;
    private readonly ApprovalHandler? _approve;
    private readonly string _excluded;
    private readonly WorktreePins _pins;
    private readonly List<Entry> _entries = [];
    private readonly List<string> _issues = [];
    private string[]? _registrations;
    private ulong _volume;
    private int _remaining = 128 * 1024 * 1024;
    internal CancellationToken Token => _budget.Token;
    internal string[] Secrets { get; }
    internal FileAccessPolicy Common { get; private set; } = null!;
    internal string Repository { get; private set; } = null!;
    internal WorktreeReport Report { get; private set; } = null!;
    internal string Fingerprint => _pins.Fingerprint;
    internal Entry Selected => _entries.Single(e => e.Info.Current);

    internal WorktreeRegistry(string excluded, Func<string[]> currentSecrets, ApprovalHandler? approve, CancellationToken caller)
    {
        _currentSecrets = currentSecrets;
        _excluded = excluded;
        _approve = approve;
        _caller = caller;
        Secrets = currentSecrets();
        _budget = CancellationTokenSource.CreateLinkedTokenSource(caller);
        _budget.CancelAfter(TimeSpan.FromSeconds(15));
        _pins = new(Token);
    }

    private async Task ConsentAsync(ApprovalRequest request)
    {
        Token.ThrowIfCancellationRequested();
        if (_approve == null) throw new GitWorktreeDeclinedException();
        Check();
        _budget.CancelAfter(Timeout.InfiniteTimeSpan);
        bool granted = await _approve(request, _caller).WaitAsync(_caller).ConfigureAwait(false);
        _caller.ThrowIfCancellationRequested();
        if (!granted) throw new GitWorktreeDeclinedException();
        _budget.CancelAfter(TimeSpan.FromSeconds(15));
        Check();
    }

    internal async Task OpenAsync(string workspace, bool mainOnly = false)
    {
        Require(Path.IsPathFullyQualified(workspace) && !workspace.StartsWith("//", StringComparison.Ordinal) &&
            !workspace.StartsWith(@"\\", StringComparison.Ordinal));
        var selected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        ValidateLocation(selected);
        _volume = _pins.BindRoot(selected).Device;
        string local = Path.Join(selected, ".git");
        FileAccessPolicy.RejectLinkedAncestors(local);
        string? linked = null;
        if (Directory.Exists(local)) Repository = selected;
        else
        {
            Require(!mainOnly);
            // Derive the prospective route lexically. No stat, traversal or pointer read
            // outside the selected checkout is permitted until its destination is approved.
            linked = Forward(selected);
            string set = Parent(linked);
            string git = Parent(set);
            Require(Path.GetFileName(set) == "worktrees" && Path.GetFileName(git) == ".git");
            ValidateName(Path.GetFileName(linked));
            Repository = Parent(git);
            ValidateLocation(Repository);
            Require(!Within(selected, Repository) && !Within(git, selected));
            await ConsentAsync(new ApprovalRequest("inspect_worktree_registry", "Read the shared Git registry?",
                $"Selected checkout\n{selected}\n\nAdministrative directory\n{linked}\n\nShared metadata\n{git}\n\n" +
                "Read the local registration paths, HEADs, branch refs, locks, repository settings and Git objects. " +
                "Visiting another checkout requires separate consent. No external configuration or helper will be loaded."))
                .ConfigureAwait(false);
            _pins.BindRoot(Repository);
        }

        Common = new(Path.Join(Repository, ".git"), _excluded);
        Require(_pins.Bind(Common.Root).Device == _volume);
        _pins.File(Common.Resolve("config"), 512 * 1024, true);
        _pins.File(Common.Resolve("packed-refs"), 4 * 1024 * 1024, true);
        foreach (var unavailable in new[] { "config.lock", "packed-refs.lock", "commondir", "reftable",
            "objects/info/alternates", "objects/info/http-alternates", "objects/info/commit-graphs.lock" })
            _pins.Absent(Common.Resolve(unavailable));
        Require(_pins.Bind(Common.Resolve("objects")).Device == _volume);
        Require(_pins.Bind(Common.Resolve("refs")).Device == _volume);

        var rows = new List<WorktreeInfo>();
        ReadEntry("main", Repository, Common, linked == null, true);
        string registrations = Common.Resolve("worktrees");
        if (LibraryIdentity.Exists(registrations))
        {
            Require(_pins.Bind(registrations).Device == _volume);
            _registrations = Registrations();
            if (_registrations.Length > 64) _issues.Add("The registry exceeds 64 linked checkouts.");
            foreach (var name in _registrations.Take(64))
            {
                Token.ThrowIfCancellationRequested();
                try
                {
                    ValidateName(name);
                    var admin = new FileAccessPolicy(Common.Resolve("worktrees/" + name), _excluded);
                    Require(_pins.Bind(admin.Root).Device == _volume);
                    string shared = GitWorktree.ResolveRoute(Line(admin.Resolve("commondir")), admin.Root);
                    Require(shared.Equals(Common.Root, Comparison));
                    string backlink = GitWorktree.ResolveRoute(Line(admin.Resolve("gitdir")), admin.Root);
                    Require(Path.GetFileName(backlink) == ".git");
                    string root = Parent(backlink);
                    ValidateLocation(root);
                    Require(!Within(Common.Root, root) && !Within(root, Repository));
                    bool current = admin.Root.Equals(linked, Comparison);
                    Require(current == root.Equals(selected, Comparison));
                    ReadEntry("linked/" + name, root, admin, current, false);
                }
                catch (Exception ex) when (Unavailable(ex))
                {
                    _issues.Add("A registration is incomplete, unsafe or unavailable. Its checkout was not visited.");
                }
            }
        }
        else _pins.Absent(registrations);

        if (rows.Count(x => x.Current) != 1)
        {
            const string warning = "The selected checkout cannot be verified.";
            _issues.Add(warning);
            if (linked != null && !rows.Any(x => x.Current))
                rows.Add(new("linked/" + Path.GetFileName(linked), selected, null, null, true, false, null, WorktreeState.Unknown, warning));
        }
        if (rows.GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1) ||
            rows.Where(x => x.Branch != null).GroupBy(x => x.Branch, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            _issues.Add("Several registrations claim one path or branch.");
        Report = new(Repository, rows.AsReadOnly(), _issues.Count == 0, _issues.AsReadOnly());
        Check();

        void ReadEntry(string id, string root, FileAccessPolicy admin, bool current, bool main)
        {
            try
            {
                var entry = Describe(id, root, admin, current, main);
                _entries.Add(entry);
                rows.Add(entry.Info);
            }
            catch (Exception ex) when (Unavailable(ex))
            {
                const string warning = "The commit, branch or administrative lock state could not be verified.";
                _issues.Add(warning);
                rows.Add(new(id, root, null, null, current, main, null, WorktreeState.Unknown, warning));
            }
        }
    }

    private Entry Describe(string id, string root, FileAccessPolicy admin, bool current, bool main)
    {
        foreach (var path in new[] { "HEAD.lock", "index.lock", "config.worktree.lock", "MERGE_HEAD", "CHERRY_PICK_HEAD",
            "REVERT_HEAD", "REBASE_HEAD", "rebase-apply", "rebase-merge", "sequencer", "BISECT_LOG" })
            _pins.Absent(admin.Resolve(path));
        bool locked = _pins.File(admin.Resolve("locked"), 4096, true) != null;
        string head = Line(admin.Resolve("HEAD"));
        _pins.File(admin.Resolve("config.worktree"), 512 * 1024, true);
        var data = new GitSource(Common, Token, main ? null : admin);
        data.Charge(128 * 1024 * 1024 - _remaining);
        try
        {
            var catalog = new GitCatalog(data);
            string? branch = null;
            if (catalog.BranchReference is { } reference)
            {
                branch = reference["refs/heads/".Length..];
                Require(head == "ref: " + reference && !branch.StartsWith('-') && !branch.EndsWith('.') &&
                    !branch.Contains("@{", StringComparison.Ordinal) && !branch.Any(c => GitInspection.Hidden(c) || " ~^:?*[".Contains(c)) &&
                    !branch.Split('/').Any(s => s.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) && Safe(branch));
                _pins.Absent(Common.Resolve(reference + ".lock"));
                if (_pins.File(Common.Resolve(reference), 4096, true) != null)
                    Require(Line(Common.Resolve(reference)) == catalog.HeadId);
            }
            else Require(head == catalog.HeadId);
            catalog.VerifyWorktreeCommit();
            data.Recheck();
            var info = new WorktreeInfo(id, root, branch, catalog.HeadId, current, main, locked,
                current ? WorktreeState.Verified : WorktreeState.Registered,
                current ? null : "Registration only. The checkout has not been visited.");
            return new(info, admin, data, catalog);
        }
        finally { _remaining = data.Remaining; }
    }

    private string[] Registrations() => Directory.EnumerateFileSystemEntries(Common.Resolve("worktrees"))
        .Take(65).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal).ToArray();

    internal void Check()
    {
        Token.ThrowIfCancellationRequested();
        Require(Secrets.SequenceEqual(_currentSecrets()));
        _pins.Verify();
        if (_registrations != null) Require(_registrations.SequenceEqual(Registrations()));
        foreach (var entry in _entries) entry.Data.Recheck();
    }

    private void ApplyRemainingBudget(GitSource data)
    {
        if (data.Remaining > _remaining) data.Charge(data.Remaining - _remaining);
    }

    private string Forward(string checkout)
    {
        string value = Line(Path.Join(checkout, ".git"));
        Require(value.StartsWith("gitdir: ", StringComparison.Ordinal));
        return GitWorktree.ResolveRoute(value[8..], checkout);
    }

    private string Line(string path)
    {
        var line = Utf8.GetString(_pins.File(path, 8192)!);
        if (line.EndsWith("\r\n", StringComparison.Ordinal)) line = line[..^2];
        else if (line.EndsWith('\n')) line = line[..^1];
        Require(line.Length != 0 && !line.Any(GitInspection.Hidden));
        return line;
    }

    internal bool Safe(string value) => SecretRedactor.Redact(value, Secrets) == value &&
        !value.Any(GitInspection.Hidden) && !value.Contains('\uFFFD');

    internal void ValidateName(string name) =>
        Require(name.Length is > 0 and <= 255 && !name.StartsWith('.') && name.Trim() == name && Safe(name) &&
            !name.Contains(':') && !name.Contains('\\') && !FileAccessPolicy.IsRestricted(name) &&
            !GitInspection.PrivateName(name) && (!OperatingSystem.IsWindows() || !name.Contains('~')));

    private void ValidateLocation(string root)
    {
        Require(root.Length <= 4096 && root != Path.GetPathRoot(root) && Safe(root) &&
            !Within(_excluded, root) && !Within(root, _excluded));
        if (OperatingSystem.IsWindows()) Require(!root.StartsWith(@"\\", StringComparison.Ordinal));
        int depth = 0;
        for (string? path = root; path != null && path != Path.GetPathRoot(path); path = Path.GetDirectoryName(path))
        {
            Require(++depth <= 128);
            var part = Path.GetFileName(path);
            Require(!FileAccessPolicy.IsRestricted(part) && !GitInspection.PrivateName(part) &&
                !part.Contains(':') && (!OperatingSystem.IsWindows() || !part.Contains('~')));
        }
    }

    private static string Parent(string path) => Path.GetDirectoryName(path) ?? throw new InvalidDataException();
    private static bool Within(string root, string path) => new FileAccessPolicy(root).Includes(path);
    internal static bool Unavailable(Exception ex) => ex is IOException or InvalidOperationException or ArgumentException or
        InvalidDataException or UnauthorizedAccessException or OverflowException or NotSupportedException;

    public void Dispose()
    {
        _pins.Dispose();
        _budget.Dispose();
    }
}

internal sealed partial class GitCatalog
{
    internal void VerifyWorktreeCommit()
    {
        Require(_head != null);
        var body = _objects.Read(_head!, "commit");
        Require(body.Length > Width * 2 + 5 && body.AsSpan().StartsWith("tree "u8) && body[Width * 2 + 5] == '\n');
        _objects.Read(Encoding.ASCII.GetString(body, 5, Width * 2), "tree");
    }
}

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using static Hermes.Tools.GitSource;

namespace Hermes.Tools;

public sealed class WorktreeCreation
{
    internal WorktreeCreation(GitWorktrees owner, string repository, string name, string nonce, string commit,
        string revision, int count, long bytes, ApprovalRequest approval)
    {
        Owner = owner;
        Repository = repository;
        Name = name;
        Nonce = nonce;
        Commit = commit;
        Revision = revision;
        FileCount = count;
        Bytes = bytes;
        Approval = approval;
    }

    internal GitWorktrees Owner { get; }
    internal string Nonce { get; }
    internal string Revision { get; }
    internal int Used;
    public string Name { get; }
    public string Repository { get; }
    public string Path => System.IO.Path.Join(Repository, ".worktrees", Name);
    public string Commit { get; }
    public string? Branch => null;
    public int FileCount { get; }
    public long Bytes { get; }
    public ApprovalRequest Approval { get; }
}

public sealed partial class GitWorktrees
{
    public Task<WorktreeCreation> ReviewCreateAsync(string workspace, string name, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string nonce = Guid.NewGuid().ToString("N");
        return ReadAsync(workspace, null, registry => Task.FromResult(registry.Plan(this, name, nonce).Review), token);
    }

    // One approval authorizes exactly one new detached checkout. Never reuse a previous
    // decision after a stale read, cancellation, partial publication or declined review.
    public Task<WorktreeInfo?> CreateAsync(WorktreeCreation review, ApprovalHandler approve,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(approve);
        token.ThrowIfCancellationRequested();
        if (review.Owner != this || Interlocked.Exchange(ref review.Used, 1) != 0)
            throw new InvalidOperationException("Request a new worktree review in the selected profile.");

        return Task.Run<WorktreeInfo?>(async () =>
        {
            using var registry = new WorktreeRegistry(_excluded, Secrets, approve, token);
            try
            {
                await registry.OpenAsync(review.Repository, mainOnly: true).ConfigureAwait(false);
                Match(registry.Plan(this, review.Name, review.Nonce));
                EnsurePublication(token);
                if (!await registry.ConfirmCreationAsync(review.Approval).ConfigureAwait(false)) return null;
                EnsurePublication(token);
                using var checkedSource = new WorktreeRegistry(_excluded, Secrets, null, token);
                await checkedSource.OpenAsync(review.Repository, mainOnly: true).ConfigureAwait(false);
                var plan = checkedSource.Plan(this, review.Name, review.Nonce);
                Match(plan);
                registry.Check();
                checkedSource.Publish(plan, Checkpoint);
                return new WorktreeInfo("linked/" + review.Name, review.Path, null, review.Commit, false, false,
                    true, WorktreeState.Verified, "Locked detached checkout. No branch or session was changed.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("Worktree creation timed out. Check both reviewed locations before retrying.");
            }
            catch (Exception ex) when (WorktreeRegistry.Unavailable(ex))
            {
                throw new InvalidOperationException("Worktree creation stopped. Inspect the reviewed staging and final locations. " +
                    "Any interrupted files were left in place for manual review.");
            }
        }, token);

        void Match(CheckoutPlan plan)
        {
            Require(plan.Review.Revision == review.Revision && plan.Review.Approval == review.Approval);
        }
    }

    internal Action<string>? Checkpoint { get; init; }
}

internal sealed record CheckoutFile(string Path, GitEntry Entry, byte[] Bytes);

internal sealed record CheckoutPlan(WorktreeCreation Review, CheckoutFile[] Files, byte[] Index, byte[] Receipt)
{
    internal string Work => Review.Path;
    internal string Admin => Path.Join(Review.Repository, ".git", "worktrees", Review.Name);
    internal string Stage => ".hermes-checkout-" + Review.Nonce;
}

internal sealed partial class WorktreeRegistry
{
    internal async Task<bool> ConfirmCreationAsync(ApprovalRequest approval)
    {
        try { await ConsentAsync(approval).ConfigureAwait(false); return true; }
        catch (GitWorktreeDeclinedException) { return false; }
    }

    internal CheckoutPlan Plan(GitWorktrees owner, string name, string nonce)
    {
        Require(Report.Complete && Selected.Info.Main && Selected.Info.Locked == false && Report.Worktrees.Count <= 64);
        Require(name.Length is > 0 and <= 40 && char.IsAsciiLetterOrDigit(name[0]) &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && !name.EndsWith('.') &&
            !name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase));
        ValidateName(name);
        FileAccessPolicy.CheckPackageSegment(name);
        ApplyRemainingBudget(Selected.Data);
        var catalog = Selected.Catalog;
        Require(!catalog.Filters && !catalog.ExternalExcludes);
        ValidateConfig(_pins.File(Common.Resolve("config"), 512 * 1024, true));
        foreach (var file in new[] { "config.worktree", "info/attributes", "info/grafts", "refs/replace", "info/sparse-checkout" })
            _pins.Absent(Common.Resolve(file));

        string parent = Path.Join(Repository, ".worktrees");
        string metadata = Common.Resolve("worktrees");
        string path = Path.Join(parent, name);
        string admin = Path.Join(metadata, name);
        string stage = ".hermes-checkout-" + nonce;
        Require(Safe(path) && Safe(admin) && path.Length <= 3800 && admin.Length <= 3800);
        _pins.Absent(Path.Join(parent, ".git"));
        Require(!Report.Worktrees.Any(e => e.Id.Equals("linked/" + name, StringComparison.OrdinalIgnoreCase) ||
            !e.Main && (Within(path, e.Path!) || Within(e.Path!, path))));
        foreach (var directory in new[] { parent, metadata })
        {
            FileAccessPolicy.RejectLinkedAncestors(directory);
            if (!LibraryIdentity.Exists(directory)) { _pins.Absent(directory); continue; }
            Require(_pins.Bind(directory).Device == _volume);
            Vacant(directory, name);
        }
        var entries = catalog.Committed(_ => true);
        _pins.File(Common.Resolve("index"), 16 * 1024 * 1024);
        var index = catalog.Index();
        Require(entries.Count <= 1024 && index.Keys.All(p => !Reserved(p)));
        var names = new Dictionary<string, (string Path, bool Folder)>(StringComparer.OrdinalIgnoreCase);
        var files = new List<CheckoutFile>();
        var manifest = new StringBuilder();
        long bytes = 0;
        foreach (var (relative, entry) in entries.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            Token.ThrowIfCancellationRequested();
            ValidateGitPath(relative);
            Require(!Reserved(relative) && entry.Regular && Path.Join(path, relative).Length < 4000 &&
                Utf8.GetByteCount(relative) < 4095 && relative.IsNormalized());
            string prefix = "";
            foreach (var part in relative.Split('/'))
            {
                if (part != ".gitignore") FileAccessPolicy.CheckPackageSegment(part);
                Require(!part.Contains('~') && !part.Equals(".gitmodules", StringComparison.OrdinalIgnoreCase));
                prefix = prefix.Length == 0 ? part : prefix + "/" + part;
                bool folder = prefix != relative;
                if (!names.TryAdd(prefix, (prefix, folder)))
                    Require(folder && names[prefix] == (prefix, true));
                Require(names.Count <= 2048);
            }

            byte[] body = catalog.Blob(entry);
            Require((bytes += body.Length) <= 16 * 1024 * 1024);
            var text = FileAccessPolicy.Decode(body);
            Require(!text.StartsWith("version https://git-lfs.github.com/spec/", StringComparison.Ordinal) &&
                !text.Any(c => GitInspection.Hidden(c) && c is not ('\t' or '\r' or '\n')) &&
                SecretRedactor.Redact(text, Secrets) == text && SecretRedactor.RedactCode(text) == text);
            files.Add(new(relative, entry, body));
            manifest.Append(entry.Mode).Append("  ").Append(entry.Id).Append("  ").Append(relative).Append('\n');
            Require(manifest.Length <= 96_000);
        }

        string commit = catalog.HeadId!;
        string stageWork = Path.Join(parent, stage), stageAdmin = Path.Join(metadata, stage);
        byte[] receipt = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, operation = nonce, repository = Repository, checkout = path, metadata = admin,
            base_commit = commit, detached = true, locked = true, staging_checkout = stageWork, staging_metadata = stageAdmin,
            file_count = files.Count, bytes, manifest_sha256 = Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(manifest.ToString())))
        });
        var approval = new ApprovalRequest("create_worktree", "Create one locked, detached checkout?",
            $"Repository   {Repository}\nSource branch   {Selected.Info.Branch ?? "(detached)"}\nBase commit   {commit}\n" +
            $"Checkout   {path}\nMetadata   {admin}\nStaging checkout   {stageWork}\nStaging metadata   {stageAdmin}\n" +
            $"Files   {files.Count} ({bytes} bytes)\n\n" +
            "Copy only the committed files. Leave this chat and all existing files, refs and indexes in place. " +
            "No new branch, fetch, helpers, hooks, local changes or dependency installation. " +
            "The .worktrees directory may appear in git status. No ignore rules will change.\n\n" +
            "Creation receipt (hermes-creation.json in the new metadata)\n" + Utf8.GetString(receipt) +
            "\n\nFile mode, object ID and path\n" + manifest);
        Check();
        return new(new(owner, Repository, name, nonce, commit, Fingerprint, files.Count, bytes, approval),
            files.ToArray(), MakeIndex(files, Selected.Data.HashBytes), receipt);
    }

    private static bool Reserved(string path) => path.Split('/')[0].Equals(".worktrees", StringComparison.OrdinalIgnoreCase);

    internal static void Vacant(string parent, string name, string? ownStage = null)
    {
        int count = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(parent))
        {
            var leaf = Path.GetFileName(path);
            Require(++count <= 1024 && !leaf.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                !leaf.Equals(".git", StringComparison.OrdinalIgnoreCase) &&
                (leaf == ownStage || !leaf.StartsWith(".hermes-checkout-", StringComparison.OrdinalIgnoreCase)));
        }
    }

    private static void ValidateConfig(byte[]? bytes)
    {
        if (bytes == null) return;
        string section = "";
        foreach (string raw in Utf8.GetString(bytes).Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            Require(!line.EndsWith('\\'));
            if (line[0] == '[')
            {
                Require(line.EndsWith(']'));
                section = line[1..^1].Split([' ', '\t'], 2)[0].ToLowerInvariant();
                Require(section is "core" or "extensions" or "remote" or "user" or "branch");
                continue;
            }
            string key = line.Split('=', 2)[0].Trim().ToLowerInvariant();
            Require(section switch
            {
                "core" => key is "repositoryformatversion" or "filemode" or "bare" or "logallrefupdates" or
                    "ignorecase" or "autocrlf" or "precomposeunicode" or "protecthfs" or "protectntfs" or "symlinks",
                "extensions" => key == "objectformat",
                "remote" => key is "url" or "fetch" or "pushurl",
                "user" or "branch" => true,
                _ => false
            });
        }
    }

    internal static byte[] MakeIndex(List<CheckoutFile> files, int width)
    {
        using var buffer = new MemoryStream();
        buffer.Write("DIRC"u8);
        Number(2);
        Number(files.Count);
        foreach (var file in files.Select(f => (File: f, Name: Utf8.GetBytes(f.Path)))
                     .OrderBy(f => f.Name, Comparer<byte[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b))))
        {
            long start = buffer.Position;
            buffer.Write(new byte[24]);
            Number(Convert.ToInt32(file.File.Entry.Mode, 8));
            buffer.Write(new byte[12]); // Unknown stat data forces a fresh comparison by clients.
            byte[] hash = Convert.FromHexString(file.File.Entry.Id);
            Require(hash.Length == width);
            buffer.Write(hash);
            buffer.WriteByte((byte)(file.Name.Length >> 8));
            buffer.WriteByte((byte)file.Name.Length);
            buffer.Write(file.Name);
            do buffer.WriteByte(0); while ((buffer.Position - start) % 8 != 0);
        }
        byte[] body = buffer.ToArray();
        buffer.Write(width == 20 ? SHA1.HashData(body) : SHA256.HashData(body));
        return buffer.ToArray();

        void Number(int value)
        {
            Span<byte> data = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(data, value);
            buffer.Write(data);
        }
    }
}

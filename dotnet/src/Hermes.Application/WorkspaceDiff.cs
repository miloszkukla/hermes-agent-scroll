using System.Text;
using Hermes.Context;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application;

public enum DiffScope { Working, Staged, All, Session }

/// <summary>Operator request. A path filter is always a literal workspace-relative name.</summary>
public sealed record WorkspaceDiff(DiffScope Scope, bool StatOnly, IReadOnlyList<string> Paths)
{
    public static WorkspaceDiff Parse(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return new(DiffScope.Working, false, []);
        if (arguments.Length > 8192 || WorkspaceReferences.HasHiddenControls(arguments) ||
            arguments.Contains('\r') || arguments.Contains('\n'))
            throw new ArgumentException("Use one line of Git filters up to 8,192 characters.");
        var paths = new List<string>();
        DiffScope? mode = null;
        bool stat = false, literal = false;
        foreach (var word in Words(arguments))
        {
            if (!literal)
            {
                if (word == "--") { literal = true; continue; }
                if (word.ToLowerInvariant() is "--stat" or "stat") { stat = true; continue; }
                if (word.ToLowerInvariant() is "staged" or "working" or "all" or "session")
                {
                    if (mode != null) throw new ArgumentException("Choose one change set per /diff request.");
                    mode = Enum.Parse<DiffScope>(word, true);
                    continue;
                }
                if (word.StartsWith('-')) throw new ArgumentException("Use --stat for a summary. Put -- before a literal path beginning with a dash.");
            }
            if (string.IsNullOrWhiteSpace(word) || paths.Count >= 32 || Path.IsPathRooted(word) ||
                word.Contains(':') || word.Split('/', '\\').Any(segment => segment is ".." or ".git" or ".hermes"))
                throw new ArgumentException("Choose up to 32 literal paths inside this project.");
            paths.Add(word);
        }
        if (literal && paths.Count == 0) throw new ArgumentException("Enter a path after --.");
        return new(mode ?? DiffScope.Working, stat, paths.AsReadOnly());
    }

    private static IEnumerable<string> Words(string value)
    {
        int i = 0;
        while (i < value.Length)
        {
            if (char.IsWhiteSpace(value[i])) { i++; continue; }
            var part = new StringBuilder();
            char quote = '\0';
            while (i < value.Length)
            {
                char next = value[i++];
                if (quote == '\0' && char.IsWhiteSpace(next)) break;
                if (quote == '\0' && next is '\'' or '"') { quote = next; continue; }
                if (next == quote) { quote = '\0'; continue; }
                if (next == '\\' && quote != '\'' && i < value.Length &&
                    (value[i] is '"' or '\'' || quote == '\0' && value[i] == ' '))
                    next = value[i++];
                part.Append(next);
            }
            if (quote != '\0') throw new ArgumentException("Close the quoted path before asking for a diff.");
            yield return part.ToString();
        }
    }
}

public sealed partial class AgentHost
{
    /// <summary>Read local changes without giving the model or the terminal any extra authority.</summary>
    public async Task<string> WorkspaceDiffAsync(string? sessionId, string? workspace, WorkspaceDiff request,
        CancellationToken token = default, ApprovalHandler? approve = null)
    {
        token.ThrowIfCancellationRequested();
        string[] secrets;
        Preferences settings;
        lock (_settingsLock)
        {
            if (_settings.Access == AccessMode.Chat || !_settings.Allows(Toolset.Files))
                throw new InvalidOperationException("Enable project file access to inspect changes.");
            if (_settings.Ssh != null || _settings.Docker != null)
                throw new InvalidOperationException("Local Git review is unavailable in an SSH or Docker workspace.");
            settings = _settings;
            secrets = KnownSecrets(settings, _temporaryKey);
        }
        if (workspace == null) throw new InvalidOperationException("Select a local project first.");
        if (sessionId != null && (Store.Get(sessionId) is not { ApiManaged: false } chat || chat.Workspace != workspace))
            throw new InvalidOperationException("The selected conversation or project changed. Reopen it before reviewing changes.");
        if (request.Scope == DiffScope.Session)
        {
            if (sessionId == null) throw new InvalidOperationException("Open a conversation with file edits first.");
            return await SessionDiffAsync(sessionId, request, secrets, token).ConfigureAwait(false);
        }

        GitChangeMode mode = request.Scope switch
        {
            DiffScope.Working => GitChangeMode.Working,
            DiffScope.Staged => GitChangeMode.Staged,
            DiffScope.All => GitChangeMode.All,
            _ => throw new ArgumentException("Choose working, staged, all or session.")
        };
        void CheckSelection()
        {
            token.ThrowIfCancellationRequested();
            if (sessionId != null && (Store.Get(sessionId) is not { ApiManaged: false } row || row.Workspace != workspace))
                throw new InvalidOperationException("The selected conversation or project changed. Reopen it before reviewing changes.");
            lock (_settingsLock)
            {
                if (_settings with { LastSession = settings.LastSession } != settings ||
                    Profile.Load() with { LastSession = _persisted.LastSession } != _persisted ||
                    !secrets.SequenceEqual(KnownSecrets(_settings, _temporaryKey)))
                    throw new InvalidOperationException("Project access settings changed. Review them before trying again.");
            }
        }

        async Task<bool> ReviewLinkedRepository(ApprovalRequest permission, CancellationToken ct)
        {
            if (approve == null || permission.ToolName != "inspect_worktree") return false;
            CheckSelection();
            if (!await approve(permission, ct).ConfigureAwait(false)) return false;
            CheckSelection();
            return true;
        }

        var changes = await GitChanges.ReadAsync(workspace, mode, request.Paths, request.StatOnly,
            Profile.Home, secrets, token, ReviewLinkedRepository).ConfigureAwait(false);
        CheckSelection();
        var report = new StringBuilder();
        if (changes.Truncated) report.AppendLine("Partial results. Some files or changes were omitted.");
        if (changes.Empty && !changes.Truncated) return "No matching changes.";
        if (!string.IsNullOrWhiteSpace(changes.Stat)) report.AppendLine(changes.Stat.TrimEnd());
        if (changes.Untracked.Count != 0)
        {
            report.AppendLine().AppendLine("Untracked files");
            foreach (var path in changes.Untracked) report.AppendLine("  + " + path);
        }
        if (!request.StatOnly && changes.Diff.Length > 0) report.AppendLine().Append(changes.Diff);
        return SecretRedactor.Redact(report.ToString().TrimEnd(), secrets);
    }

    private async Task<string> SessionDiffAsync(string id, WorkspaceDiff request, string[] secrets, CancellationToken token)
    {
        using var lease = Claim(id);
        var tools = HistoryTools(id);
        if (tools == null) return "No retained file edits in this live conversation.";
        var summary = new StringBuilder("Retained checkpoints in this conversation\n");
        var patches = new StringBuilder();
        int count = 0;
        foreach (var change in tools.FileHistory().Reverse())
        {
            token.ThrowIfCancellationRequested();
            if (request.Paths.Count > 0 && !request.Paths.Contains(change.Path, StringComparer.Ordinal)) continue;
            if (++count > 100 || patches.Length >= TextPatch.MaxDiffLength)
            {
                summary.AppendLine("Further changes omitted. Narrow the request to a file.");
                break;
            }
            string kind = !change.ExistedBefore ? "added" : change.ExistsAfter ? "edited" : "removed";
            summary.AppendLine($"{change.CheckpointId}  {kind}  {change.Path}");
            if (request.StatOnly) continue;
            var version = await tools.InspectFileAsync(change.CheckpointId, change.Path, token).ConfigureAwait(false);
            patches.AppendLine().AppendLine(change.CheckpointId + "  " + change.Path);
            patches.AppendLine(version.AfterAvailable ? version.Diff ?? "No changes." :
                "Comparison unavailable. The workspace version no longer matches this checkpoint.");
        }
        if (count == 0) return "No matching retained file edits in this live conversation.";
        return SecretRedactor.Redact(summary.Append(patches).ToString().TrimEnd(), secrets);
    }
}

using Hermes.Application;
using Hermes.Tools;

namespace Hermes.Migration;

public static class OpenClawMigration
{
    /// <summary>Inspect the default agent in a selected OpenClaw home without creating a profile.</summary>
    public static MigrationPreview Preview(string sourceHome, string root, string profileName,
        MigrationOptions? options = null, CancellationToken cancellationToken = default)
    {
        return AgentMigration.Preview(MigrationKind.OpenClaw, sourceHome, root, profileName, options, cancellationToken);
    }

    public static Profile Import(MigrationPreview preview, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!preview.IsOpenClaw)
            throw new ArgumentException("Choose an OpenClaw migration preview.", nameof(preview));
        return HermesMigration.Import(preview, cancellationToken);
    }
}

internal sealed partial class MigrationSource
{
    private void ReadOpenClaw()
    {
        // The configuration also selects the workspace and identifies literals to
        // mask in Markdown. Read it even when the provider itself is deselected.
        const int configLimit = 1024 * 1024;
        string? config = ReadText("openclaw.json", configLimit)
            ?? ReadText("clawdbot.json", configLimit) ?? ReadText("moltbot.json", configLimit);
        var settings = OpenClawSettings.Parse(config, _secrets);
        if (Options.Provider && config != null)
        {
            (Provider, Settings) = settings.Provider(_secrets, Warnings);
            Settings.Validate();
        }

        Warnings.Add("OpenClaw sessions, credentials, scripts and external workspaces are excluded.");
        if (!Options.Identity && !Options.Memory && !Options.Skills)
            return;
        string? workspace = SelectWorkspace(settings);
        if (workspace != null)
        {
            if (Options.Identity && ReadText(workspace + "/SOUL.md") is { } soul && !string.IsNullOrWhiteSpace(soul))
                Documents.Add("SOUL.md", Redact(soul));
            if (Options.Memory)
            {
                AddNotes(workspace, "MEMORY.md", MemoryStore.MemoryLimit, daily: true);
                AddNotes(workspace, "USER.md", MemoryStore.UserLimit, daily: false);
            }
        }
        if (Options.Skills)
        {
            if (workspace == null)
                ReadSkills("skills");
            else
                ReadSkills(workspace + "/skills", "skills", workspace + "/.agents/skills");
        }
    }

    private string? SelectWorkspace(OpenClawSettings settings)
    {
        if (settings.Workspace is { } configured)
        {
            // Resolve conventional home aliases against the selected backup.
            // Never expand host variables or access the current user's home.
            string path = configured.Replace('\\', '/');
            foreach (string alias in new[] { "~/.openclaw/", "~/.clawdbot/", "~/.moltbot/" })
                if (path.StartsWith(alias, StringComparison.Ordinal))
                {
                    path = path[alias.Length..];
                    break;
                }
            if (!path.Split('/').Contains("..") && !path.Any(FileAccessPolicy.UnsafeControl))
            {
                if (Path.IsPathFullyQualified(path))
                    path = Path.GetRelativePath(SourceHome, path).Replace('\\', '/');
                if (path.StartsWith("./", StringComparison.Ordinal))
                    path = path[2..];
                path = path.TrimEnd('/');
                if (!Path.IsPathRooted(path) && path.Split('/').All(SafeSegment) &&
                    Directory.Exists(_source.Resolve(path)))
                    return path;
            }
            Warnings.Add("The configured workspace is unavailable or outside the selected home. Its files were skipped.");
            return null;
        }
        if (settings.AgentId is { } id && id != "main")
        {
            if (id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
                Directory.Exists(_source.Resolve("workspace-" + id)))
                return "workspace-" + id;
            Warnings.Add("The default agent's workspace was unavailable. Other agents' workspaces were skipped.");
            return null;
        }
        return new[] { "workspace", "workspace.default", "workspace-main" }
            .FirstOrDefault(name => Directory.Exists(_source.Resolve(name)));

        static bool SafeSegment(string part) => part.Length is > 0 and <= 255 && !part.StartsWith('.') &&
            !FileAccessPolicy.IsRestricted(part) && !part.AsSpan().ContainsAny(':', '$', '~') &&
            part.ToLowerInvariant() is not ("agents" or "credentials" or "secrets" or "logs" or "sessions");
    }

    private void AddNotes(string workspace, string name, int limit, bool daily)
    {
        var notes = new NoteBuffer(this, name, limit);
        notes.Append(ReadText(workspace + "/" + name));
        if (daily)
        {
            string folder = workspace + "/memory";
            string path = _source.Resolve(folder);
            if (Directory.Exists(path))
            {
                var files = Directory.EnumerateFiles(path, "*.md").Take(4097).ToArray();
                if (files.Length > 4096)
                    throw new InvalidDataException("OpenClaw has over 4096 daily files. Exclude memory or reduce the selection.");
                int count = 0;
                foreach (string file in files.Order(StringComparer.Ordinal))
                {
                    _token.ThrowIfCancellationRequested();
                    string leaf = Path.GetFileName(file);
                    if (leaf.StartsWith('.') || FileAccessPolicy.IsRestricted(leaf))
                        continue;
                    notes.Append(ReadText(folder + "/" + leaf));
                    count++;
                }
                if (count > 0)
                    Warnings.Add($"Merged {count} daily files with long-term memory and removed duplicate entries.");
            }
        }
        notes.Publish();
    }
}

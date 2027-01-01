using System.Globalization;
using System.Text;
using Hermes.Context;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    /// <summary>
    /// Save a reviewed, private transcript without a model call or chat turn lease.
    /// The callback must ask for this exact export even when chat tool approvals are automatic.
    /// </summary>
    public async Task<string?> SaveAsync(string sessionId, SaveCommand command,
        Func<SavePreview, CancellationToken, Task<bool>> approve, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(approve);
        token.ThrowIfCancellationRequested();
        string format = SaveCommand.Canonical(command.Format);
        string[] secrets;
        lock (_settingsLock) secrets = KnownSecrets(_settings, _temporaryKey);

        using var destination = SaveTarget(format, command.Filename);
        if (SaveCommand.UnsafePath(destination.Target) ||
            SecretRedactor.Redact(destination.Target, secrets) != destination.Target)
            throw new ArgumentException("Choose a local path without credentials or hidden characters.");
        var snapshot = Store.ReadForSave(sessionId, token);
        destination.Capture();
        var document = new SaveDocument(snapshot, format, command.Redact, secrets, token);
        var preview = new SavePreview(destination.Target, format, document.Content, document.Omissions, command.Redact,
            document.ByteCount, snapshot.Messages.Count, snapshot.AttachmentCount, snapshot.ToolCount);
        token.ThrowIfCancellationRequested();
        bool approved = await approve(preview, token).WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!approved) return null;

        destination.Publish(Encoding.UTF8.GetBytes(preview.Content), null, token, move =>
        {
            lock (_settingsLock)
            {
                if (!secrets.SequenceEqual(KnownSecrets(_settings, _temporaryKey)))
                    throw new InvalidOperationException("Credentials changed during review. Preview the export again.");
                Store.PublishSave(snapshot, move, token);
            }
        });
        return destination.Target;
    }

    private ReviewedDestination SaveTarget(string format, string? filename)
    {
        if (filename == null)
        {
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            return ReviewedDestination.ProfileExport(Profile.Home, $"hermes_conversation_{stamp}-{Guid.NewGuid():N}.{format}");
        }
        SaveCommand.ValidateName(filename, format);
        if (filename.Length > 8192 || filename != filename.Trim() || filename.Split('/', '\\').Contains("..") ||
            filename.StartsWith("//", StringComparison.Ordinal) || filename.StartsWith(@"\\", StringComparison.Ordinal) ||
            !OperatingSystem.IsWindows() && (filename.Contains('\\') || filename.Contains(':')) ||
            Path.IsPathRooted(filename) && !Path.IsPathFullyQualified(filename))
            throw new ArgumentException("Choose a local filename or path without hidden characters or parent traversal.");
        _ = new UTF8Encoding(false, true).GetByteCount(filename);
        if (filename.StartsWith('~'))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (home.Length == 0 || filename[1] is not ('/' or '\\') || Path.IsPathRooted(filename[2..]))
                throw new ArgumentException("Use ~/ followed by a relative filename.");
            filename = Path.Combine(home, filename[2..]);
        }
        string target = Path.GetFullPath(filename);
        string leaf = Path.GetFileName(target);
        if (leaf.StartsWith('.') || FileAccessPolicy.IsRestricted(leaf) || leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            leaf.ToLowerInvariant() is "agents.md" or "claude.md" or "skill.md" or "soul.md" ||
            new FileAccessPolicy(Path.Combine(Profile.Root, "profiles")).Includes(target))
            throw new UnauthorizedAccessException("Choose an ordinary export file outside profile and instruction paths.");
        return new ReviewedDestination(Path.GetDirectoryName(target)!, leaf);
    }
}

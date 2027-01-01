using System.Text;
using System.Text.Json;
using Hermes.Context;
using Hermes.LocalModels;
using Hermes.Tools;
using FileStamp = Hermes.Tools.FileAccessPolicy.FileStamp;

namespace Hermes.Application;

/// <summary>Local operator status. Never forward the reason or the local notice to remote clients.</summary>
public sealed record PauseState(bool ProfilePaused, bool GlobalPaused, string? Reason, DateTimeOffset? EngagedAt)
{
    public bool IsPaused => ProfilePaused || GlobalPaused;
    public string Notice => IsPaused
        ? $"Hermes is paused{(Reason == null ? "" : $" ({Reason})")}. New work is on hold."
        : "Hermes is running.";

    public override string ToString() => IsPaused ? "Hermes is paused." : "Hermes is running.";
}

public sealed class DispatchPausedException : InvalidOperationException
{
    public DispatchPausedException() : base("Hermes is paused. New work is on hold.") { }
}

/// <summary>File presence gates new dispatches only. Body parsing is optional and confined to local status requests.</summary>
public sealed class DispatchPause
{
    private const string Name = "ESTOP";
    private const int MaxBytes = 8192;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private readonly Scope _local;
    private readonly Scope _root;
    private readonly Action? _beforeChange;

    public DispatchPause(Profile profile) : this(profile, null) { }

    internal DispatchPause(Profile profile, Action? beforeChange)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _local = new(profile.Home);
        _root = new(profile.Root);
        _beforeChange = beforeChange;
    }

    public bool IsPaused => _local.Present() || _root.Present();

    public void EnsureRunning()
    {
        if (IsPaused) throw new DispatchPausedException();
    }

    public PauseState Read()
    {
        bool local = _local.Present(), global = _root.Present();
        var body = local ? _local.Metadata() : null;
        if (body == null && global) body = _root.Metadata();
        return new(local, global, body?.Reason, body?.Time);
    }

    /// <summary>Report only the stop the corresponding Resume call can clear.</summary>
    public PauseState ReadScope(bool global)
    {
        var scope = global ? _root : _local;
        if (!scope.Present()) return new(false, false, null, null);
        var body = scope.Metadata();
        return new(!global, global, body?.Reason, body?.Time);
    }

    public void Engage(string? reason = null, bool global = false)
    {
        var scope = global ? _root : _local;
        string? note = Clean(reason);
        var expected = scope.Target();
        if (note == null && expected != null) return;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { reason = note, engaged_at = DateTimeOffset.UtcNow });
        var published = scope.Files.WriteAtomic(Name, payload, expected != null, Private, () =>
        {
            _beforeChange?.Invoke();
            if (scope.Target() != expected) throw Changed();
        });
        if (published == null || scope.Target() != published) throw Changed();
    }

    public bool Resume(bool global = false)
    {
        var scope = global ? _root : _local;
        if (scope.Target() is not { } expected) return false;
        _beforeChange?.Invoke();
        if (scope.Target() != expected) throw Changed();

        // Move the entry aside first. Never unlink the live sentinel path after an identity check,
        // since a concurrent pause could have replaced the entry between the two operations.
        string held = Path.Join(scope.Files.Root, ".hermes-estop-" + Guid.NewGuid().ToString("N"));
        // Unix no-overwrite moves can use link + unlink. Use a single rename into our random slot.
        File.Move(scope.Path, held, overwrite: !OperatingSystem.IsWindows());
        try
        {
            scope.CheckFolder();
            if (FileAccessPolicy.Stamp(held) != expected) throw Changed();
            File.Delete(held);
            return true;
        }
        catch
        {
            // A replacement may have won the race to the rename. Restore it without overwriting any newer stop.
            scope.CheckFolder();
            File.Move(held, scope.Path);
            throw;
        }
    }

    private static IOException Changed() => new("The pause file changed. Check pause status before trying again.");

    private static string? Clean(string? reason)
    {
        if (reason == null) return null;
        int count = 0;
        for (int i = 0; i < reason.Length;)
        {
            if (++count > 300 || !Rune.TryGetRuneAt(reason, i, out var rune) || Rune.IsControl(rune) ||
                rune.Value is 0x200B or 0x200E or 0x200F or 0x2060 or 0xFEFF or >= 0x2028 and <= 0x202E or >= 0x2066 and <= 0x2069)
                throw new ArgumentException("Use a pause reason of up to 300 characters without control characters.", nameof(reason));
            i += rune.Utf16SequenceLength;
        }
        reason = reason.Trim();
        if (reason.Length == 0) return null;
        // Masking short credentials can expand the text. Keep our own output readable on reload.
        var clean = SecretRedactor.Redact(reason);
        return clean.Length <= 300 ? clean : string.Concat(clean.EnumerateRunes().Take(300));
    }

    private static bool Unavailable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or
            System.Security.SecurityException or EntryPointNotFoundException or DllNotFoundException;

    private sealed class Scope
    {
        internal readonly FileAccessPolicy Files;
        internal readonly string Path;
        private readonly string _directory;
        private readonly FileStamp? _identity;

        internal Scope(string directory)
        {
            _directory = System.IO.Path.TrimEndingDirectorySeparator(directory);
            try { Files = new(PhysicalDirectory(_directory)); }
            catch (Exception ex) when (Unavailable(ex)) { Files = new(_directory); }
            Path = System.IO.Path.Join(Files.Root, Name);
            try { _identity = Folder(); }
            catch (Exception ex) when (Unavailable(ex)) { }
        }

        private static string PhysicalDirectory(string path)
        {
            // macOS may put a standard temporary directory under /var/folders or /tmp.
            // Resolve just the OS's first-level aliases. Keep all user-chosen components link-free.
            if (!OperatingSystem.IsMacOS() || !(path == "/var" || path.StartsWith("/var/", StringComparison.Ordinal) ||
                path == "/tmp" || path.StartsWith("/tmp/", StringComparison.Ordinal))) return path;
            string alias = path[..4];
            var link = new DirectoryInfo(alias).LinkTarget;
            if (link == null) return path;
            if (System.IO.Path.GetFullPath(link, "/") != "/private" + alias) throw Changed();
            return "/private" + path;
        }

        private FileStamp Folder()
        {
            if (PhysicalDirectory(_directory) != Files.Root) throw Changed();
            FileAccessPolicy.RejectLinkedAncestors(Files.Root);
            return FileAccessPolicy.Stamp(Files.Root, directory: true);
        }

        internal void CheckFolder()
        {
            if (Folder() != _identity) throw Changed();
        }

        // File.Exists collapses access failures and broken links to false. Only a genuine missing
        // directory entry in the original, still-accessible scope permits dispatch.
        private bool Exists()
        {
            CheckFolder();
            try
            {
                _ = File.GetAttributes(Path);
                return true;
            }
            catch (FileNotFoundException)
            {
                CheckFolder();
                return false;
            }
        }

        internal bool Present()
        {
            try { return Exists(); }
            catch (Exception ex) when (Unavailable(ex)) { return true; }
        }

        internal FileStamp? Target()
        {
            if (!Exists()) return null;
            var target = FileAccessPolicy.Stamp(Path);
            if (new FileInfo(Path).Length > MaxBytes)
                throw new IOException("Inspect the oversized ESTOP file before changing it.");
            return target;
        }

        internal (string? Reason, DateTimeOffset? Time)? Metadata()
        {
            try
            {
                CheckFolder();
                // Acquire walks each parent without following links and uses nonblocking opens on Unix.
                // A zero-length, linked, nonregular or inaccessible file remains an engaged pause.
                using var handle = LocalFiles.Acquire(Path, executable: false);
                var identity = LocalFiles.Inspect(handle);
                if (identity.Length is <= 0 or > MaxBytes) return null;
                var data = new byte[(int)identity.Length];
                if (LocalFiles.ReadAt(handle, data, data.Length, 0) != data.Length) return null;
                using var current = LocalFiles.Acquire(Path, executable: false);
                if (LocalFiles.Inspect(handle) != identity || LocalFiles.Inspect(current) != identity) return null;
                CheckFolder();

                int start = data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
                var json = JsonElement.Parse(data.AsSpan(start), new() { AllowDuplicateProperties = false, MaxDepth = 8 });
                if (json.ValueKind != JsonValueKind.Object) return null;
                string? reason = json.TryGetProperty("reason", out var value) && value.ValueKind == JsonValueKind.String
                    ? Clean(value.GetString()) : null;
                DateTimeOffset? time = json.TryGetProperty("engaged_at", out value) && value.ValueKind == JsonValueKind.String &&
                    value.TryGetDateTimeOffset(out var when) ? when : null;
                return (reason, time);
            }
            catch (Exception ex) when (Unavailable(ex) || ex is JsonException or InvalidOperationException) { return null; }
        }
    }
}

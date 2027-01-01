using System.Text;
using Hermes.Context;
using Hermes.Core;
using Hermes.Documents;

namespace Hermes.Tools;

public sealed partial class MemoryStore
{
    private sealed record MemoryImage(string Identity, byte[]? Bytes, int MissingParents);

    private MemoryImage ReadImage(string relative, int? missingParents = null, string? reviewed = null)
    {
        int count = missingParents ?? LibraryIdentity.CountMissingParents(_profile, relative);
        string identity = LibraryIdentity.Capture(_profile, [relative], missingParents: [count], reviewed: reviewed);
        string path = _profile.Resolve(relative);
        byte[]? bytes = null;
        if (LibraryIdentity.Exists(path))
        {
            var stamp = FileAccessPolicy.Stamp(path);
            using var pin = FileAccessPolicy.PinGitPointer(path, stamp);
            const UnixFileMode unsafeBits = UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit |
                UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly) ||
                !OperatingSystem.IsWindows() && (File.GetUnixFileMode(pin) & unsafeBits) != 0)
                throw new UnauthorizedAccessException("Choose a writable, non-executable note file.");
            bytes = FileAccessPolicy.ReadPinned(path, pin, stamp, FileLimit);
        }
        if (LibraryIdentity.Capture(_profile, [relative], missingParents: [count], reviewed: identity) != identity)
            throw new IOException("The saved notes changed while they were being read.");
        return new(identity, bytes, count);
    }

    private static string? DecodeImage(byte[]? bytes) => bytes == null ? null : FileAccessPolicy.Decode(bytes);

    private static bool HasBom(byte[]? bytes) => bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);

    private ToolResult Stage(ILibraryInbox inbox, MemoryImage image, string target, string updated, CancellationToken token)
    {
        byte[] after = Encoding.UTF8.GetBytes(updated);
        if (HasBom(image.Bytes)) after = [.. Encoding.UTF8.Preamble, .. after];
        var file = new LibraryFile(RelativePath(target), image.Bytes, after);
        var plan = new LibraryPlan("memory", target, null, "update", [file], Identity: image.Identity,
            MissingParents: image.Bytes == null ? [image.MissingParents] : null);
        ValidatePlan(plan);
        Verify(file, image.Identity, image.MissingParents, token);
        return inbox.Stage(plan, token);
    }

    internal void ValidatePlan(LibraryPlan plan) => ReviewedFile(plan);

    // Check the journal independently of disk. A stale proposal must remain inspectable.
    // The snapshots are cloned before any await so the validated bytes cannot be changed by the caller.
    private static LibraryFile ReviewedFile(LibraryPlan plan)
    {
        if (plan is not { Area: "memory", Action: "update", Target: "memory" or "user", Category: null,
                Teaching: false, Identity: { Length: 64 } identity, Files: [{ After: not null } image] } ||
            !identity.All(char.IsAsciiHexDigitLower) || !LibraryIdentity.ValidCounts(plan) || image.Path != RelativePath(plan.Target) ||
            image.Before is { Length: > FileLimit } || image.After.Length > FileLimit)
            throw InvalidPlan();

        var file = new LibraryFile(image.Path, image.Before?.ToArray(), image.After.ToArray());
        var previous = DecodeImage(file.Before);
        string updated = FileAccessPolicy.Decode(file.After);
        if (HasBom(file.Before) != HasBom(file.After) || UnsafeImage(previous) || UnsafeImage(updated))
            throw InvalidPlan();
        var before = Parse(previous);
        var after = Parse(updated);
        if (string.Join(Separator, after) != updated || before.SequenceEqual(after) ||
            after.Distinct(StringComparer.Ordinal).Count() != after.Length ||
            before.Except(after, StringComparer.Ordinal).Skip(100).Any() ||
            after.Except(before, StringComparer.Ordinal).Skip(100).Any())
            throw InvalidPlan();
        try
        {
            ValidateSize(previous, plan.Target, updated);
            foreach (var entry in after) Validate(entry);
        }
        catch (ArgumentException) { throw InvalidPlan(); }
        return file;

        static bool UnsafeImage(string? value) => value != null &&
            (PlainText.HiddenCharacters().IsMatch(value) ||
             value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) || SecretRedactor.Redact(value) != value);
        static InvalidDataException InvalidPlan() =>
            new("This memory proposal is invalid or contains sensitive or unsafe text.");
    }

    private static LibraryConflictException Conflict() =>
        new("The saved notes changed or are unavailable. Review the current entries before proposing another update.");

    private static bool InvalidTarget(Exception error) => error is IOException or InvalidDataException or
        UnauthorizedAccessException or NotSupportedException or ArgumentException;

    private void Verify(LibraryFile file, string? identity, int missingParents, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        MemoryImage current;
        try { current = ReadImage(file.Path, missingParents, identity); }
        catch (Exception ex) when (InvalidTarget(ex)) { throw Conflict(); }
        if (identity != current.Identity || (current.Bytes == null) != (file.Before == null) ||
            !current.Bytes.AsSpan().SequenceEqual(file.Before))
            throw Conflict();
        token.ThrowIfCancellationRequested();
    }

    internal async Task ApplyPlanAsync(LibraryPlan plan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        LibraryFile file;
        FileStream lease;
        int missingParents;
        try
        {
            file = ReviewedFile(plan);
            missingParents = plan.MissingParents?[0] ?? 0;
            Verify(file, plan.Identity, missingParents, token);
            lease = await LibraryLease.AcquireAsync(_profile, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (InvalidTarget(ex)) { throw Conflict(); }
        using (lease)
        {
            MemoryImage? current = null;
            try
            {
                if (missingParents > 0) current = ReadImage(file.Path);
            }
            catch (Exception ex) when (InvalidTarget(ex)) { throw Conflict(); }
            Verify(file, plan.Identity, missingParents, token);
            var published = _profile.WriteAtomic(file.Path, file.After!, replace: file.Before != null, mode: null,
                beforePublish: () => Verify(file, current?.Identity ?? plan.Identity, current?.MissingParents ?? missingParents, token));
            // Once the rename has happened a failure is uncertain. Never present it as a safe retry.
            if (published != FileAccessPolicy.Stamp(_profile.Resolve(file.Path)) ||
                ReadImage(file.Path).Bytes is not { } written || !written.AsSpan().SequenceEqual(file.After))
                throw new IOException("The saved notes could not be verified after publication.");
        }
    }
}

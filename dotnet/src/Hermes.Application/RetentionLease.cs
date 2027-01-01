using Hermes.Core;
using Hermes.Storage;
using Hermes.Tools;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Application;

// These are kernel locks on fixed, profile-local files. No runtime-dir mutex or
// thread ownership. Never remove the files, including after an unclean shutdown.
internal sealed class RetentionLease : IDisposable
{
    private readonly string _path;
    private readonly FileAccessPolicy.FileStamp _identity;
    private SafeFileHandle _handle;

    private RetentionLease(string home, string name, bool exclusive, bool create)
    {
        FileAccessPolicy.Stamp(home, directory: true);
        var folder = ProfileLedgerGuard.Folder(home);
        if (create) Directory.CreateDirectory(folder);
        _path = Path.Combine(folder, name);
        if (create && !LibraryIdentity.Exists(_path))
        {
            try { LifetimeFile.Open(_path, create: true, exclusive: true).Dispose(); }
            catch (IOException) when (LibraryIdentity.Exists(_path)) { }
        }
        _identity = FileAccessPolicy.Stamp(_path);
        _handle = Open(exclusive);
    }

    private SafeFileHandle Open(bool exclusive)
    {
        var handle = LifetimeFile.Open(_path, create: false, exclusive);
        try
        {
            Check(handle);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private void Check(SafeFileHandle handle)
    {
        FileAccessPolicy.CheckPlanHandle(handle, _identity);
        if (FileAccessPolicy.Stamp(_path) != _identity) throw new IOException("The profile lease changed.");
    }

    internal void Check() => Check(_handle);
    internal string Identity => $"{_identity.Device:x16}{_identity.Number:x16}{_identity.Modified:x16}{_identity.Nanos:x16}";
    public void Dispose() => _handle.Dispose();

    // Register before opening settings, sessions or any secondary store. A
    // concurrent exclusive pass refuses a new host while it owns admission.
    internal sealed class Registration(RetentionLease client) : IDisposable
    {
        private RetentionLease? _owned = client;
        internal RetentionLease Attach() => Interlocked.Exchange(ref _owned, null) ?? throw new InvalidOperationException();
        public void Dispose() => _owned?.Dispose();
    }

    internal static Registration Register(string home)
    {
        using var entry = new RetentionLease(home, "entry", exclusive: false, create: true);
        using var draft = Draft(home);
        var client = new RetentionLease(home, "clients", exclusive: false, create: true);
        try
        {
            entry.Check();
            return new(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static RetentionLease Draft(string home, bool exclusive = false) =>
        new(home, "drafts", exclusive, create: !exclusive);

    // Backup stages have no active profile and must not acquire its lock files.
    internal static RetentionLease? SavedDraft(string home) =>
        LibraryIdentity.Exists(ProfileLedgerGuard.Folder(home)) ? new(home, "drafts", exclusive: false, create: false) : null;

    internal static RetentionLease Policy(string home) =>
        new(home, "policy", exclusive: true, create: true);

    // The admission lock remains exclusive from before dropping our shared
    // registration until after restoring it. Never upgrade in an async context.
    internal T Alone<T>(string home, Func<Action, T> action)
    {
        using var entry = new RetentionLease(home, "entry", exclusive: true, create: false);
        using var drafts = Draft(home, exclusive: true);
        Check();
        _handle.Dispose();
        try
        {
            _handle = Open(exclusive: true);
            return action(() =>
            {
                entry.Check();
                Check();
                drafts.Check();
            });
        }
        finally
        {
            _handle.Dispose();
            _handle = Open(exclusive: false);
        }
    }
}

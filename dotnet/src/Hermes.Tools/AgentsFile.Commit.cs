using Microsoft.Win32.SafeHandles;
using IOPath = System.IO.Path;

namespace Hermes.Tools;

public sealed partial class AgentsFile
{
    private static readonly Lock Commits = new();

    private void Publish(byte[] bytes, Action? verify, Action? afterPublish, CancellationToken token)
    {
        lock (Commits)
        {
            var locks = new List<SafeFileHandle>();
            try
            {
                if (OperatingSystem.IsWindows())
                    foreach (var folder in _folders)
                        locks.Add(FileAccessPolicy.PreventInstructionsFolderMove(folder.Path, folder.Identity));
                VerifyCore();
                string name = ".hermes-tmp-" + Guid.NewGuid().ToString("N");
                string staging = Local(name);
                using var staged = Stage(staging, bytes, token);
                try
                {
                    verify?.Invoke();
                    token.ThrowIfCancellationRequested();
                    VerifyCore();
                    staged.Check(staging);
                    Commit(name, staged, afterPublish, token);
                }
                finally
                {
                    // After a successful rollback our file is back under its temporary name.
                    // On conflict this path can instead be the user's original. Never unlink it.
                    try
                    {
                        if (!Missing(staging))
                        {
                            staged.Check(staging);
                            File.Delete(staging);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            finally
            {
                foreach (var handle in locks) handle.Dispose();
            }
        }
    }

    private Entry Stage(string path, byte[] bytes, CancellationToken token)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Delete };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        SafeFileHandle? guard = null;
        try
        {
            using (var stream = new FileStream(path, options))
            {
                var stamp = FileAccessPolicy.Stamp(path);
                FileAccessPolicy.CheckPlanHandle(stream.SafeFileHandle, stamp);
                guard = FileAccessPolicy.PinInstructions(path, stamp);
                VerifyCore();
                token.ThrowIfCancellationRequested();
                stream.Write(bytes);
                if (!OperatingSystem.IsWindows() && _original?.Mode is { } mode)
                    File.SetUnixFileMode(stream.SafeFileHandle, mode);
                stream.Flush(flushToDisk: true);
            }
            var staged = Entry.Open(path);
            try
            {
                FileAccessPolicy.CheckPlanHandle(guard, FileAccessPolicy.Stamp(path));
                if (!bytes.AsSpan().SequenceEqual(staged.Bytes)) throw Changed();
                return staged;
            }
            catch
            {
                staged.Dispose();
                throw;
            }
        }
        catch
        {
            if (guard != null)
            {
                try
                {
                    FileAccessPolicy.CheckPlanHandle(guard, FileAccessPolicy.Stamp(path));
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
        finally { guard?.Dispose(); }
    }

    private void Commit(string name, Entry staged, Action? afterPublish, CancellationToken token)
    {
        string staging = Local(name);
        string backup = OperatingSystem.IsWindows() ? Local(".hermes-tmp-" + Guid.NewGuid().ToString("N")) : staging;
        bool published = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows())
                FileAccessPolicy.PublishUnixInstructions(Project.Handle, name, exchange: _original != null);
            else if (_original == null)
                File.Move(staging, Target, overwrite: false);
            else
            {
                if (!Missing(backup)) throw Changed();
                File.Replace(staging, Target, backup);
            }
            published = true;
            afterPublish?.Invoke();
            VerifyProject();
            staged.Check(Target);
            _original?.Check(backup);
            token.ThrowIfCancellationRequested();
            if (_original != null) File.Delete(backup);
        }
        catch (Exception failure)
        {
            try
            {
                if (published)
                {
                    // Roll back only when both sides still match the approved exchange.
                    staged.Check(Target);
                    if (_original == null)
                        File.Delete(Target);
                    else
                    {
                        _original.Check(backup);
                        if (!OperatingSystem.IsWindows())
                            FileAccessPolicy.PublishUnixInstructions(Project.Handle, name, exchange: true);
                        else
                        {
                            if (!Missing(staging)) throw Changed();
                            File.Replace(backup, Target, staging);
                        }
                        _original.Check(Target);
                    }
                }
                else if (OperatingSystem.IsWindows() && _original != null && !Missing(backup))
                {
                    // ReplaceFile can fail after moving the original to the requested backup.
                    _original.Check(backup);
                    File.Move(backup, Target, overwrite: false);
                }
            }
            catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                string message = _original == null ? "The new AGENTS.md changed. Review it before retrying." :
                    $"AGENTS.md changed during publication. Review it and the recovery file {IOPath.GetFileName(backup)} in the same project.";
                throw new IOException(message, new AggregateException(failure, rollback));
            }
            throw;
        }
    }
}

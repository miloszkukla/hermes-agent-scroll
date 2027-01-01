using System.Text;
using Hermes.Mcp;
using Hermes.Tools;
using Microsoft.Win32.SafeHandles;
using static Hermes.Tools.FileAccessPolicy;

namespace Hermes.Application;

internal sealed partial class McpPolicyFile
{
    internal void Save(string json, Action check, CancellationToken token) =>
        Save(json, check, token, afterExchange: null);

    // Tests use this seam to interleave a non-cooperating editor with verification.
    internal void Save(string json, Action check, CancellationToken token, Action? afterExchange)
    {
        lock (_gate)
        {
            RequireOpen();
            _saving = true;
        }
        try
        {
            token.ThrowIfCancellationRequested();
            VerifyCore();
            if (_policy == null || string.IsNullOrWhiteSpace(json) || json.Length > PolicyLimit || json[0] == '\ufeff')
                throw Changed();
            int prefix = _policy.Bom ? Encoding.UTF8.Preamble.Length : 0;
            int length = Strict.GetByteCount(json) + prefix;
            if (length > PolicyLimit) throw Changed();
            McpPickerPolicy.Inspect(json);

            using var writer = _profile.LockSettings(path => Acquire(path, token));
            VerifyCore();
            var bytes = new byte[length];
            try
            {
                if (prefix != 0) Encoding.UTF8.Preamble.CopyTo(bytes);
                Strict.GetBytes(json, bytes.AsSpan(prefix));
                Publish(bytes, writer, check, token, afterExchange);
            }
            finally { Array.Clear(bytes); }
        }
        catch (RecoveryNeeded) { throw; }
        catch (DispatchPausedException) { throw; }
        catch
        {
            token.ThrowIfCancellationRequested();
            _lifetime.ThrowIfCancellationRequested();
            throw Changed();
        }
        finally
        {
            lock (_gate)
            {
                _disposed = true;
                _saving = false;
                Release();
            }
        }
    }

    private static string Temporary() => ".hermes-mcp-" + Guid.NewGuid().ToString("N") + ".tmp";

    private void Publish(byte[] bytes, FileStream writer, Action check, CancellationToken token, Action? afterExchange)
    {
        string name = Temporary();
        string path = Path.Join(_home, name);
        FileStamp? own = null;
        SafeFileHandle? pin = null;
        bool exchanged = false;
        try
        {
            using var stream = new FileStream(Writer(name, create: true), FileAccess.ReadWrite);
            var identity = Stamp(path);
            CheckPlanHandle(stream.SafeFileHandle, identity);
            own = identity;
            // Keep a pin across closing the writer. On Windows only a metadata
            // handle may stay open during ReplaceFile.
            pin = OperatingSystem.IsWindows() ? PinInstructions(path, identity) : OpenUnix(name);
            CheckPlanHandle(pin, identity);
            VerifyFolders();
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(stream.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            stream.Dispose();

            using var staged = Read(name, PolicyLimit) ?? throw Changed();
            CheckPlanHandle(pin, staged.Identity);
            if (!bytes.AsSpan().SequenceEqual(staged.Bytes)) throw Changed();
            VerifyCore();
            CheckWriter(writer);
            token.ThrowIfCancellationRequested();
            check();

            string target = Path.Join(_home, PolicyName);
            string backup = OperatingSystem.IsWindows() ? Temporary() : name;
            string displaced = Path.Join(_home, backup);
            lock (_gate)
            {
                if (_disposed) throw Changed();
                VerifyCore();
                CheckWriter(writer);
                staged.Check(path);
                _lifetime.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (OperatingSystem.IsWindows())
                {
                    if (LibraryIdentity.Exists(displaced)) throw Changed();
                    File.Replace(path, target, displaced);
                }
                else Exchange(name);
                exchanged = true;
            }

            try
            {
                afterExchange?.Invoke();
                VerifyFolders();
                Check(SettingsName, _settings);
                CheckWriter(writer);
                staged.Check(target);
                _policy!.Check(displaced);
                Remove(backup, _policy.Identity);
            }
            catch
            {
                // Both names must still be ours. In particular a late independent
                // edit of mcp.json must not be overwritten by an attempted rollback.
                try
                {
                    VerifyFolders();
                    _policy!.Check(displaced);
                    staged.Check(target);
                    if (OperatingSystem.IsWindows()) File.Replace(displaced, target, path);
                    else Exchange(name);
                    exchanged = false;
                    _policy.Check(target);
                    staged.Check(path);
                }
                catch { throw new RecoveryNeeded(exchanged ? backup : name); }
                throw;
            }
        }
        finally
        {
            // Hold the pin through cleanup. A recycled inode must never authorize deletion.
            using (pin)
            {
                if (!exchanged && own.HasValue)
                {
                    try { Remove(name, own.Value); }
                    catch { throw new RecoveryNeeded(name); }
                }
            }
        }
    }

    private void CheckWriter(FileStream writer) =>
        CheckPlanHandle(writer.SafeFileHandle, Stamp(Path.Join(_home, "settings.lock")));

    internal sealed class RecoveryNeeded(string name) :
        IOException($"MCP publication could not be verified. Check mcp.json and {name} privately before continuing.");
}

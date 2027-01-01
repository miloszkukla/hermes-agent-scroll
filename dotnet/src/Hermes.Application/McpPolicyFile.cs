using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Mcp;
using Hermes.Tools;
using Microsoft.Win32.SafeHandles;
using static Hermes.Tools.FileAccessPolicy;

namespace Hermes.Application;

// One offline review of one physical profile. Directory modification times change
// as this and other clients take the settings lock, so only bind their identities.
internal sealed partial class McpPolicyFile : IDisposable
{
    private const int PolicyLimit = 256 * 1024;
    private const string PolicyName = "mcp.json", SettingsName = "settings.json";
    private static readonly UTF8Encoding Strict = new(false, true);
    private readonly Profile _profile;
    private readonly CancellationToken _lifetime;
    private readonly string _home;
    private readonly List<(string Path, FileStamp Identity, SafeFileHandle Handle)> _folders = [];
    private readonly Lock _gate = new();
    private Captured? _policy, _settings;
    private Preferences? _preferences;
    private string? _json;
    private bool _saving, _disposed;

    private McpPolicyFile(Profile profile, CancellationToken token)
    {
        _profile = profile;
        _lifetime = token;
        _home = ProfileFileLock.PhysicalPath(profile.Home);
    }

    private sealed class Captured(SafeFileHandle pin, FileStamp identity, byte[] bytes) : IDisposable
    {
        internal FileStamp Identity => identity;
        internal byte[] Bytes => bytes;
        internal bool Bom => bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        internal string Decode() => Strict.GetString(Bom ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes);

        internal void Check(string path)
        {
            if (Stamp(path) != identity) throw Changed();
            byte[] current = ReadPinned(path, pin, identity, bytes.Length);
            try
            {
                if (!current.AsSpan().SequenceEqual(bytes)) throw Changed();
            }
            finally { Array.Clear(current); }
        }

        public void Dispose()
        {
            pin.Dispose();
            Array.Clear(bytes);
        }
    }

    private static IOException Changed() =>
        new("The MCP configuration or profile changed or could not be verified. Reopen the manager.");

    internal static McpPolicyFile Open(Profile profile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        McpPolicyFile? file = null;
        try
        {
            file = new(profile, token);
            file.Capture();
            return file;
        }
        catch
        {
            file?.Dispose();
            token.ThrowIfCancellationRequested();
            throw Changed();
        }
    }

    private void Capture()
    {
        if (_home.StartsWith(@"\\", StringComparison.Ordinal) || _home.StartsWith("//", StringComparison.Ordinal))
            throw Changed();
        var chain = new Stack<string>();
        for (var dir = new DirectoryInfo(_home); dir != null; dir = dir.Parent)
        {
            if (chain.Count == 128) throw Changed();
            chain.Push(dir.FullName);
        }
        foreach (var path in chain)
        {
            _lifetime.ThrowIfCancellationRequested();
            var identity = Stamp(path, directory: true);
            var handle = OperatingSystem.IsWindows()
                ? PreventInstructionsFolderMove(path, identity)
                : HoldPlanFolder(path, identity);
            _folders.Add((path, identity, handle));
        }

        _settings = Read(SettingsName, 1024 * 1024);
        if (_settings == null) _preferences = new();
        else
        {
            var content = _settings.Decode();
            // Typed deserialization skips unknown settings, including their duplicates.
            using var parsed = JsonDocument.Parse(content, new JsonDocumentOptions { AllowDuplicateProperties = false });
            _preferences = Profile.ParseSettings(content);
        }
        _policy = Read(PolicyName, PolicyLimit);
        if (_policy != null)
        {
            _json = _policy.Decode();
            McpPickerPolicy.Inspect(_json);
        }
        VerifyCore();
    }

    private Captured? Read(string name, int maximum)
    {
        var path = Path.Join(_home, name);
        if (!LibraryIdentity.Exists(path)) return null;
        var identity = Stamp(path);
        var pin = OperatingSystem.IsWindows() ? PinInstructions(path, identity) : OpenUnix(name);
        try { return new Captured(pin, identity, ReadPinned(path, pin, identity, maximum)); }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    internal Preferences Settings
    {
        get
        {
            lock (_gate)
            {
                RequireOpen();
                return _preferences!;
            }
        }
    }

    internal string? Json
    {
        get
        {
            lock (_gate)
            {
                RequireOpen();
                return _json;
            }
        }
    }

    private void RequireOpen()
    {
        ObjectDisposedException.ThrowIf(_disposed || _saving, this);
        _lifetime.ThrowIfCancellationRequested();
    }

    internal void Verify()
    {
        lock (_gate)
        {
            RequireOpen();
            try { VerifyCore(); }
            catch
            {
                _lifetime.ThrowIfCancellationRequested();
                throw Changed();
            }
        }
    }

    private void VerifyFolders()
    {
        foreach (var folder in _folders)
        {
            if (Stamp(folder.Path, directory: true) != folder.Identity) throw Changed();
            CheckPlanHandle(folder.Handle, folder.Identity, directory: true);
        }
    }

    private void Check(string name, Captured? file)
    {
        var path = Path.Join(_home, name);
        if (file != null) file.Check(path);
        else if (LibraryIdentity.Exists(path)) throw Changed();
    }

    private void VerifyCore()
    {
        _lifetime.ThrowIfCancellationRequested();
        VerifyFolders();
        Check(SettingsName, _settings);
        Check(PolicyName, _policy);
        VerifyFolders();
    }

    private void Release()
    {
        _json = null;
        _preferences = null;
        _policy?.Dispose();
        _settings?.Dispose();
        foreach (var folder in _folders) folder.Handle.Dispose();
        _folders.Clear();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (!_saving) Release();
        }
    }
}

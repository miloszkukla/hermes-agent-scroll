using Hermes.Tools;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Application;

/// <summary>Bind the operator's directory to its identity across launch, approval and subsequent reads.</summary>
internal sealed class ApiBackgroundWorkspace : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly FileAccessPolicy.FileStamp _identity;
    private readonly string _profile;
    private readonly string _path;

    public ApiBackgroundWorkspace(Profile profile, string path)
    {
        _profile = profile.Home;
        _path = path;
        _identity = SideJobPlan.CheckFolder(path, profile, []);
        try { _handle = FileAccessPolicy.HoldPlanFolder(path, _identity); }
        catch (Exception ex) when (WorkspaceReferences.FileFailure(ex)) { throw Changed(); }
    }

    private static InvalidOperationException Changed() =>
        new("The selected workspace changed. Review the project before starting again.");

    public void Check()
    {
        try
        {
            FileAccessPolicy.RejectLinkedAncestors(_path);
            if (FileAccessPolicy.Stamp(_path, directory: true) != _identity) throw Changed();
            FileAccessPolicy.CheckPlanHandle(_handle, _identity, directory: true);
        }
        catch (Exception ex) when (WorkspaceReferences.FileFailure(ex)) { throw Changed(); }
    }

    internal void Match(Profile profile, string? path, FileAccessPolicy.FileStamp? stamp)
    {
        Check();
        if (_profile != profile.Home || _path != path || _identity != stamp) throw Changed();
    }

    public void Dispose() => _handle.Dispose();
}

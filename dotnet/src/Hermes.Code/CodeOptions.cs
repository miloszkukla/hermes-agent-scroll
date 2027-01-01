using Hermes.Tools;

namespace Hermes.Code;

/// <summary>Operator-owned local interpreter and per-invocation limits. An absent configuration disables the tool.</summary>
public sealed record CodeOptions(string Interpreter, int TimeoutSeconds = 300, int MaxToolCalls = 50)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Interpreter) || !Path.IsPathFullyQualified(Interpreter) ||
            Interpreter.Any(FileAccessPolicy.UnsafeControl) || Interpreter.StartsWith("//", StringComparison.Ordinal) ||
            Interpreter.StartsWith(@"\\", StringComparison.Ordinal) ||
            OperatingSystem.IsWindows() && !Interpreter.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose the absolute path of a local Python 3 interpreter.");
        if (TimeoutSeconds is < 1 or > 600)
            throw new ArgumentException("Choose a Python timeout from 1 to 600 seconds.");
        if (MaxToolCalls is < 0 or > 50)
            throw new ArgumentException("Choose from 0 to 50 tool calls per Python run.");
    }
}

internal sealed record InterpreterStamp(string Path, long Length, DateTime WriteTime, DateTime CreationTime, UnixFileMode Permissions)
{
    internal static InterpreterStamp Inspect(CodeOptions options, string profileHome, string workspace)
    {
        options.Validate();
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
            throw new CodeFailure("Select a local workspace before approving Python code.");
        var project = new FileAccessPolicy(workspace);
        var profile = new FileAccessPolicy(profileHome);
        var parent = Directory.GetParent(profile.Root);
        if (parent?.Name.Equals("profiles", StringComparison.OrdinalIgnoreCase) == true)
            profile = new FileAccessPolicy(parent.FullName);
        FileAccessPolicy.RejectLinkedAncestors(project.Root);
        FileAccessPolicy.RejectLinkedAncestors(profile.Root);
        if (profile.Includes(project.Root) || project.Includes(profile.Root))
            throw new CodeFailure("Choose a project outside the profile tree.");

        void CheckLocation(string path)
        {
            if (project.Includes(path) || profile.Includes(path))
                throw new CodeFailure("Choose a Python interpreter installed outside the project and profile.");
            if (Directory.GetParent(path) is { } folder)
                FileAccessPolicy.RejectLinkedAncestors(folder.FullName);
        }

        // A system python3 commonly links to a versioned executable. Approve and start the resolved file.
        var requested = System.IO.Path.GetFullPath(options.Interpreter);
        CheckLocation(requested);
        var executable = new FileInfo(requested);
        if (executable.LinkTarget != null)
        {
            if (executable.ResolveLinkTarget(returnFinalTarget: true) is not FileInfo resolved)
                throw new CodeFailure("The configured Python interpreter is unavailable.");
            executable = resolved;
            CheckLocation(executable.FullName);
        }
        if (!FileAccessPolicy.IsRegular(executable.FullName) || executable.Length == 0)
            throw new CodeFailure("The configured Python interpreter must be an existing regular executable file.");
        var mode = OperatingSystem.IsWindows() ? 0 : File.GetUnixFileMode(executable.FullName);
        if (!OperatingSystem.IsWindows() && ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0 ||
            (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0))
            throw new CodeFailure("Choose an executable Python interpreter without group or public write access.");
        if (OperatingSystem.IsWindows() && !executable.FullName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new CodeFailure("Choose a Python .exe file.");
        return new InterpreterStamp(executable.FullName, executable.Length, executable.LastWriteTimeUtc, executable.CreationTimeUtc, mode);
    }
}

using System.Text.RegularExpressions;

namespace Hermes.Tools;

/// <summary>Operator-owned configuration for running terminal commands in a local Docker Engine.</summary>
public sealed record DockerTerminalOptions(
    string Image, string? Executable = null, bool AllowNetwork = false, bool WritableWorkspace = false)
{
    private static readonly Regex ImageName = new(
        @"\A(?:[a-z0-9][a-z0-9.-]*(?::[0-9]{1,5})?/)?[a-z0-9][a-z0-9._-]*(?:/[a-z0-9][a-z0-9._-]*)*" +
        @"(?::[A-Za-z0-9_][A-Za-z0-9_.-]*)?(?:@sha256:[a-f0-9]{64})?\z",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Image) || Image.Length > 512 || Image.Contains("..", StringComparison.Ordinal) ||
            !ImageName.IsMatch(Image))
            throw new ArgumentException("Choose a local Docker image name, optionally with a tag or sha256 digest.");
        if (Executable != null && (!Path.IsPathFullyQualified(Executable) || Executable.Any(char.IsControl) ||
            OperatingSystem.IsWindows() && !Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Specify an absolute Docker CLI executable path or leave it unset.");
    }
}

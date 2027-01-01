namespace Hermes.Application;

public sealed record DesktopLaunch(string? Home = null, string ProfileName = "default", string? Session = null,
    string? Workspace = null, string? Model = null, bool NewChat = false)
{
    public const string Help = """
        Hermes Desktop
        Hermes.Desktop [--home ROOT] [--profile NAME] [--session ID | --new [--workspace DIR] [--model ID]]

        --home ROOT       Native data root containing the profiles directory.
        -p, --profile     Use the named profile. The default name is default.
        -r, --session     Resume a local conversation by ID.
        --new             Open the new-chat composer with any existing draft.
        --workspace DIR   Select a folder for a new conversation.
        --model ID        Select a model on the current provider for a new conversation.

        A workspace or model implies --new. No prompt is sent on startup.
        """;

    public static DesktopLaunch Parse(string[] args)
    {
        var seen = new HashSet<string>();
        var launch = new DesktopLaunch();
        for (var index = 0; index < args.Length; index++)
        {
            string flag = args[index] switch { "-p" => "--profile", "-r" => "--session", _ => args[index] };
            if (OperatingSystem.IsMacOS() && flag.StartsWith("-psn_", StringComparison.Ordinal)) continue;
            if (!seen.Add(flag)) throw new ArgumentException($"Duplicate argument {flag}.");
            string Take()
            {
                if (++index >= args.Length || string.IsNullOrWhiteSpace(args[index]) ||
                    args[index].StartsWith('-') || args[index].Any(char.IsControl))
                    throw new ArgumentException($"A value is required after {flag}.");
                return args[index];
            }
            launch = flag switch
            {
                "--home" => launch with { Home = Path.GetFullPath(Take()) },
                "--profile" => launch with { ProfileName = Take() },
                "--session" => launch with { Session = Take() },
                "--new" => launch with { NewChat = true },
                "--workspace" => launch with { Workspace = Path.GetFullPath(Take()), NewChat = true },
                "--model" => launch with { Model = Take(), NewChat = true },
                _ => throw new ArgumentException("Unrecognized desktop option.\n\n" + Help)
            };
        }

        if (!Profile.ValidName(launch.ProfileName)) throw new ArgumentException("Invalid agent profile name.");
        if (launch.Session != null && launch.NewChat)
            throw new ArgumentException("A saved chat retains its own model and project. Use --session by itself.");
        if (launch.Workspace != null && !Directory.Exists(launch.Workspace))
            throw new DirectoryNotFoundException("Choose an existing project directory.");
        return launch;
    }
}

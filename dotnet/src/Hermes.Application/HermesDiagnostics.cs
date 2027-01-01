using System.Numerics;
using System.Runtime.InteropServices;

namespace Hermes.Application;

/// <summary>Local operator output. Only fixed labels, numeric versions and bounded counts leave this projection.</summary>
public static class HermesDiagnostics
{
    // Assembly version is common to both clients and survives single-file publishing.
    // Avoid informational versions and product strings, which can include arbitrary build metadata.
    public static string Version { get; } = Numeric(typeof(HermesDiagnostics).Assembly.GetName().Version);

    public static string VersionDetails { get; } =
        $"Hermes .NET {Version}\nRuntime             .NET {Numeric(Environment.Version)}\nPlatform            {Platform()} ({ProcessArchitecture()})";

    public static string Summary(Preferences? settings)
    {
        const string footer = "Local summary only. Names, paths, credentials and chat text are omitted. Nothing was uploaded.";
        if (settings == null) return $"{VersionDetails}\n\nSettings            unavailable\n\n{footer}";

        var access = settings.Access switch
        {
            AccessMode.Ask => "Ask before changes",
            AccessMode.ReadOnly => "Read only",
            AccessMode.Chat => "Chat only",
            _ => "unknown"
        };
        return string.Join('\n',
            VersionDetails, "",
            $"Access              {access}",
            $"Default workspace   {Configured(settings.Workspace)}",
            $"Primary model       {Configured(settings.Model)}",
            $"Tool groups         {Groups(settings.DisabledToolsets)}",
            $"Fallback routes     {Fallbacks(settings.Fallbacks)}",
            $"Optional settings   {Optional(settings)}",
            $"Context capacity    {Context(settings.ContextWindow)}",
            $"Response limit      {Response(settings.ContextWindow, settings.OutputTokens)}",
            $"Turn limit          {Turns(settings.MaxIterations)}",
            "", footer);

        static string Configured(string? value) => string.IsNullOrWhiteSpace(value) ? "unset" : "set";
    }

    private static string Numeric(System.Version? version) => version == null ? "unknown" :
        FormattableString.Invariant($"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}");

    private static string Platform() => OperatingSystem.IsWindows() ? "Windows" :
        OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsLinux() ? "Linux" : "other";

    private static string ProcessArchitecture() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.X86 => "x86",
        Architecture.Arm64 => "arm64",
        Architecture.Arm => "arm",
        _ => "other"
    };

    private static string Groups(Toolset disabled)
    {
        if ((disabled & ~Toolset.All) != 0) return "unknown";
        int total = BitOperations.PopCount((uint)Toolset.All);
        int enabled = total - BitOperations.PopCount((uint)disabled);
        return FormattableString.Invariant($"{enabled} of {total} enabled");
    }

    private static string Fallbacks(FallbackPlan? plan) => plan switch
    {
        null => "0 configured",
        { First: null } or { Second: null, Third: not null } => "unknown",
        { Second: null } => "1 configured",
        { Third: null } => "2 configured",
        _ => "3 configured"
    };

    private static string Optional(Preferences settings)
    {
        if (settings.Docker != null && settings.Ssh != null) return "unknown";
        int count = Present(settings.Subagents) + Present(settings.Transcription) + Present(settings.Speech) +
            Present(settings.Images) + Present(settings.Code) + Present(settings.Docker) + Present(settings.Ssh);
        return FormattableString.Invariant($"{count} of 6 configured");

        static int Present(object? value) => value == null ? 0 : 1;
    }

    private static string Context(int tokens) => tokens switch
    {
        < 4096 or > 10_000_000 => "unknown",
        <= 32_000 => "up to 32,000 tokens",
        <= 128_000 => "32,001 to 128,000 tokens",
        _ => "over 128,000 tokens"
    };

    private static string Response(int context, int tokens) =>
        context is < 4096 or > 10_000_000 || tokens >= context ? "unknown" : tokens switch
        {
            < 1 => "unknown",
            <= 4096 => "up to 4,096 tokens",
            <= 16_384 => "4,097 to 16,384 tokens",
            _ => "over 16,384 tokens"
        };

    private static string Turns(int rounds) => rounds switch
    {
        < 1 or > 500 => "unknown",
        <= 10 => "1 to 10 rounds",
        <= 50 => "11 to 50 rounds",
        _ => "51 to 500 rounds"
    };
}

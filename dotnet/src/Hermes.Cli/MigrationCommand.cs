using Hermes.Migration;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private int Migrate(CancellationToken token)
    {
        var kind = _args.Action switch
        {
            "openclaw" => MigrationKind.OpenClaw,
            "claude-code" => MigrationKind.ClaudeCode,
            "codex" => MigrationKind.Codex,
            "cursor" => MigrationKind.Cursor,
            _ => MigrationKind.Hermes
        };
        int index = kind == MigrationKind.Hermes ? 1 : 2;
        if (kind == MigrationKind.Hermes && _args.Has("source"))
            throw new ArgumentException("Supply the Hermes home directly, or name an agent before --source.");
        if (_args.Has("profile") || _args.At(index + 1) != null || _args.Has("source") && _args.At(index) != null)
            throw new ArgumentException("Use migrate [AGENT] SOURCE --name NAME to create a new profile.");
        string source = _args.Get("source") ?? _args.Require(index, "Supply the source home directory.");
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        string name = _args.Get("name") ?? throw new ArgumentException("Supply a new profile name with --name.");
        string root = _args.Get("home") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HermesDotNet");
        var options = new MigrationOptions(!_args.Has("no-provider"), !_args.Has("no-identity"),
            !_args.Has("no-memory"), !_args.Has("no-skills"), !_args.Has("no-sessions"));
        var report = AgentMigration.Preview(kind, source, root, name, options, token);
        bool applied = _args.Has("apply");
        if (applied)
            HermesMigration.Import(report, token);

        var summary = new List<string>
        {
            applied ? "Imported " + report.ProfileName : "Preview for " + report.ProfileName,
            $"Agent        {report.Kind}",
            $"Source       {report.SourceHome}",
            $"Destination  {report.DestinationHome}",
            $"Provider     {report.Provider ?? "none"}",
            $"Model        {report.Model ?? "none"}",
            $"Identity     {(report.Identity ? "yes" : "no")}",
            $"Instructions {(report.Instructions ? "yes" : "no")}",
            $"Memory files {report.MemoryFiles}",
            $"Entries      {report.MemoryEntries}",
            $"Skills       {report.Skills}",
            $"Sessions     {report.Sessions}"
        };
        summary.AddRange(report.Warnings.Select(warning => "• " + warning));
        if (!applied)
            summary.Add("Run the same command with --apply to import this selection.");
        return Print(new
        {
            applied, report.Kind, report.IsOpenClaw, report.SourceHome, report.DestinationHome, report.ProfileName, report.Provider, report.Model,
            report.Identity, report.Instructions, report.MemoryFiles, report.MemoryEntries, report.Skills, report.Sessions, report.Warnings
        }, string.Join('\n', summary));
    }
}

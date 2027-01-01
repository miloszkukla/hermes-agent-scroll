using System.Text;
using System.Text.Json.Nodes;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private Task<int> TrajectoriesAsync(CancellationToken token) => _args.Action switch
    {
        "export" => ExportTrajectoryAsync(Resolve(_args.Require(2, "Supply the session ID."), _args.Has("archived")).Id,
            _args.Get("output") ?? _args.At(3), token),
        "generate" => GenerateTrajectoriesAsync(token),
        "compress" => CompressTrajectoriesAsync(token),
        _ => throw new ArgumentException("Use trajectory export, generate or compress. See docs/Trajectories.md.")
    };

    private string[] ResearchSecrets()
    {
        var settings = _host.Settings;
        string?[] names = [settings.KeyVariable, settings.Subagents?.KeyVariable, settings.Speech?.KeyVariable,
            settings.Transcription?.KeyVariable, "API_SERVER_KEY"];
        return names.Where(s => !string.IsNullOrEmpty(s)).Select(s => Environment.GetEnvironmentVariable(s!))
            .OfType<string>().Where(s => s.Length > 0).Distinct().ToArray();
    }

    private IChatProvider ResearchProvider(HttpClient http, int? limit = null)
    {
        if (string.IsNullOrWhiteSpace(_host.Settings.Model))
            throw new ArgumentException("Select a model with --model or configure a profile.");
        var options = _host.Settings.Provider();
        if (limit != null)
            options = options with { MaxOutputTokens = Math.Min(limit.Value, options.MaxOutputTokens) };
        return createProvider?.Invoke(options) ?? new HttpChatProvider(http, options);
    }

    private async Task<int> ExportTrajectoryAsync(string id, string? destination, CancellationToken token)
    {
        var session = _host.Store.Get(id) ?? throw new KeyNotFoundException("No matching session.");
        var rows = _host.Store.Messages(id);
        var codec = new TrajectoryCodec(ResearchSecrets(), _args.Has("include-reasoning"));
        // Historical schemas are not persisted. Describe only the observed tools, without loading external servers.
        var observed = rows.SelectMany(r => r.ToolCalls ?? []).Select(c => c.Name).Distinct()
            .Select(name => new ToolDefinition(name, "Observed in this session.", """{"type":"object"}"""));
        var entry = codec.Encode(rows, observed, session.Model ?? _host.Settings.Model, session.UpdatedAt);
        string line = entry.ToJsonString();
        if (destination is null or "-")
        {
            await output.WriteLineAsync(line.AsMemory(), token);
            return 0;
        }
        await SavePrivateAsync(destination, Encoding.UTF8.GetBytes(line + "\n"), false, token);
        return Print(new { id, path = Path.GetFullPath(destination), completed = entry["completed"] }, destination);
    }

    private static FileStreamOptions PrivateFile() => OperatingSystem.IsWindows()
        ? new() { Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None }
        : new() { Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite };

    private static async Task WriteDatasetAsync(string path, bool replace, Func<TextWriter, Task> write, CancellationToken token)
    {
        if (!replace && File.Exists(path))
            throw new IOException("Choose a new output file. The destination already exists.");
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new StreamWriter(temporary, new UTF8Encoding(false), PrivateFile()))
            {
                stream.NewLine = "\n";
                await write(stream);
                await stream.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, replace);
        }
        finally { File.Delete(temporary); }
    }

    private static async IAsyncEnumerable<string> DatasetLinesAsync(TextReader reader,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        while (await reader.ReadLineAsync(token) is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(line))
                yield return line;
        }
    }

    private static string HumanPrompt(JsonObject row)
    {
        if (row["conversations"] is JsonArray turns)
            return TrajectoryCodec.Field(turns.FirstOrDefault(t => TrajectoryCodec.Field(t, "from") == "human"), "value") ?? "";
        if (row["messages"] is JsonArray messages)
            return TrajectoryCodec.Field(messages.FirstOrDefault(t => TrajectoryCodec.Field(t, "role") == "user"), "content") ?? "";
        return "";
    }
}

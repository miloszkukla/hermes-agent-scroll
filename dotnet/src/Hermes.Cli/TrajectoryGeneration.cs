using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Tools;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private (string Prompt, JsonObject Metadata) ResearchPrompt(string line)
    {
        if (!line.TrimStart().StartsWith('{'))
        {
            GuardWriteControl(line);
            return (line, new JsonObject());
        }
        var record = TrajectoryCodec.ParseRecord(line);
        string prompt = TrajectoryCodec.Field(record, "prompt") ?? TrajectoryCodec.Field(record, "query") ??
            TrajectoryCodec.Field(record, "input") ?? HumanPrompt(record);
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("Expected a text prompt, prompt field or first human message.");
        GuardWriteControl(prompt);
        var metadata = record["metadata"]?.DeepClone() as JsonObject ?? new JsonObject();
        if (record["id"] is { } id)
            metadata["id"] = id.DeepClone();
        return (prompt, metadata);
    }

    private async Task<JsonObject> GenerateTrajectoryAsync(IChatProvider provider, WorkspaceTools tools,
        ToolDefinition[] available, TrajectoryCodec codec, int index, int batch, string prompt, JsonObject metadata,
        CancellationToken token)
    {
        var settings = _host.Settings;
        var rows = new List<ChatMessage> { new("system", codec.Protocol(available)), new("user", prompt) };
        var compressor = new ContextCompressor(settings.ContextWindow, settings.OutputTokens,
            ContextCompressor.EstimateTools(available)) { KnownSecrets = ResearchSecrets() };
        await new AgentLoop(provider).RunAsync(rows, available, tools.ExecuteAsync, row =>
        {
            rows.Add(row);
            return Task.CompletedTask;
        }, _ => { }, compressor.SelectAsync, maxIterations: settings.MaxIterations, cancellationToken: token);
        if (!_args.Has("keep-unreasoned") && !rows.Any(m => m.Role == "assistant" && TrajectoryCodec.HasReasoning(m)))
            return new JsonObject
            {
                ["prompt_index"] = index, ["discarded"] = "no_reasoning", ["prompt"] = codec.Redact(prompt)
            };

        var timestamp = DateTimeOffset.UtcNow;
        var record = codec.Encode(rows, available, settings.Model, timestamp);
        var clean = (JsonObject)codec.Scrub(metadata)!;
        clean["model"] = record["model"]!.DeepClone();
        clean["batch_num"] = batch;
        clean["timestamp"] = timestamp;
        record["prompt_index"] = index;
        record["metadata"] = clean;
        record["partial"] = false;
        record["api_calls"] = rows.Count(m => m.Role == "assistant");
        record["toolsets_used"] = available.Length == 0 ? new JsonArray() : new JsonArray("file_tools");
        var stats = new JsonObject();
        var errors = new JsonObject();
        var outcomes = rows.Where(m => m.Role == "tool").ToLookup(m => m.ToolName ?? "");
        foreach (var name in outcomes.Select(g => g.Key).Union(["read_file", "search_files"]))
        {
            int count = outcomes[name].Count(), failure = outcomes[name].Count(m => m.IsError);
            stats[codec.Redact(name)] = new JsonObject
            {
                ["count"] = count, ["success"] = count - failure, ["failure"] = failure
            };
            errors[codec.Redact(name)] = failure;
        }
        record["tool_stats"] = stats;
        record["tool_error_counts"] = errors;
        return record;
    }

    private async Task<int> GenerateTrajectoriesAsync(CancellationToken token)
    {
        string source = _args.Get("input") ?? _args.At(2) ?? "-";
        string destination = _args.Get("output") ?? throw new ArgumentException("Supply --output DIR for the dataset.");
        int size = _args.Number("batch-size") ?? 50;
        int maximum = _args.Number("max-samples") ?? int.MaxValue;
        if (size is < 1 or > 1000 || maximum < 1 || destination == "-" || _args.Get("resume") is { Length: > 0 })
            throw new ArgumentException("Use --batch-size 1–1000, --max-samples N, --output DIR and optionally --resume.");
        string? workspace = _args.Has("read-only")
            ? Workspace(_args.Get("workspace") ?? throw new ArgumentException("Use --read-only with an explicit --workspace DIR."))
            : null;
        if (_args.Has("workspace") && workspace == null || _args.Has("access"))
            throw new ArgumentException("Research generation permits only --read-only --workspace DIR or chat-only access.");
        string directory = Path.GetFullPath(destination);
        if (source != "-" && SamePath(source, Path.Combine(directory, "trajectories.jsonl")))
            throw new ArgumentException("Choose a different input file. Generation replaces the combined dataset on resume.");
        bool dryRun = _args.Has("dry-run");
        bool resume = _args.Has("resume");
        if (!dryRun) _host.Pause.EnsureRunning();
        using var sourceFile = source == "-" ? null : File.OpenText(source);
        using var http = HttpChatProvider.CreateClient();
        IChatProvider? provider = dryRun || resume ? null : ResearchProvider(http);
        var budget = RunBudget();
        using var tools = new WorkspaceTools(_host.Profile.Home, workspace);
        var available = tools.Definitions.Where(t => t.Name is "read_file" or "search_files" &&
            _host.Settings.Allows(t.Name)).ToArray();
        if (workspace != null && available.Length == 0)
            throw new ArgumentException("The selected profile disables the Files toolset.");
        var codec = new TrajectoryCodec(ResearchSecrets(), _args.Has("include-reasoning"));
        var identity = new
        {
            format = "hermes-dotnet-v1", model = codec.Redact(_host.Settings.Model),
            route = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { _host.Settings.Protocol, _host.Settings.BaseUrl, workspace }))),
            include_reasoning = _args.Has("include-reasoning"), keep_unreasoned = _args.Has("keep-unreasoned"),
            tools = available.Select(t => t.Name).ToArray()
        };
        var checkpoint = Path.Combine(directory, "checkpoint.json");
        var combined = Path.Combine(directory, "trajectories.jsonl");
        if (!dryRun && !resume && Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
            throw new ArgumentException("Choose a new or empty output directory, or use --resume for an existing run.");
        if (resume && !File.Exists(checkpoint))
            throw new InvalidDataException("No generation checkpoint here. Use a new directory without --resume.");
        if (!dryRun)
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(directory);
            else
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        using var lease = dryRun ? null : new FileStream(Path.Combine(directory, ".generation.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string manifest = JsonSerializer.Serialize(identity);
        if (resume)
        {
            if (await File.ReadAllTextAsync(checkpoint, token) != manifest)
                throw new InvalidDataException("Model route, workspace, reasoning options or tools differ from the original generation.");
        }
        else if (!dryRun)
            await SavePrivateAsync(checkpoint, Encoding.UTF8.GetBytes(manifest), false, token);

        var previous = new Dictionary<string, int>(StringComparer.Ordinal);
        var shards = new List<string>();
        if (resume)
        {
            foreach (var path in Directory.EnumerateFiles(directory, "batch_*.jsonl").Order(StringComparer.Ordinal))
            {
                if (new FileInfo(path).LinkTarget != null || Path.GetFileName(path) != $"batch_{shards.Count + 1:D6}.jsonl")
                    throw new InvalidDataException("Resume requires an unbroken sequence of ordinary dataset shards.");
                using var file = File.OpenText(path);
                await foreach (string line in DatasetLinesAsync(file, token))
                {
                    var existing = TrajectoryCodec.ParseRecord(line);
                    var prompt = TrajectoryCodec.Field(existing, "discarded") == "no_reasoning"
                        ? TrajectoryCodec.Field(existing, "prompt") : HumanPrompt(codec.ReadTrajectory(existing));
                    if (string.IsNullOrWhiteSpace(prompt))
                        throw new InvalidDataException("Incomplete dataset shard.");
                    previous[prompt] = previous.GetValueOrDefault(prompt) + 1;
                }
                shards.Add(path);
            }
        }

        int processed = 0, skipped = 0, discarded = 0, failures = 0, saved = 0;
        var pending = new List<string>();
        long bufferedChars = 0;
        async Task ProcessPromptAsync(string line, int index)
        {
            string prompt;
            JsonObject metadata;
            try { (prompt, metadata) = ResearchPrompt(line); }
            catch (Exception ex) when (ex is ArgumentException or JsonException)
            {
                failures++;
                diagnostics.WriteLine($"Prompt {index} is invalid. Supply plain text or a supported JSON object.");
                return;
            }

            string redacted = codec.Redact(prompt);
            if (previous.GetValueOrDefault(redacted) > 0)
            {
                previous[redacted]--;
                skipped++;
                return;
            }
            if (dryRun)
                return;
            _host.Pause.EnsureRunning();
            provider ??= ResearchProvider(http);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (budget != null)
                timeout.CancelAfter(budget.Value);
            try
            {
                var entry = await GenerateTrajectoryAsync(provider, tools, available, codec, index,
                    shards.Count + 1, prompt, metadata, timeout.Token);
                string serialized = entry.ToJsonString();
                pending.Add(serialized);
                bufferedChars += serialized.Length;
                if (entry.ContainsKey("discarded"))
                    discarded++;
                else
                    saved++;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
            {
                failures++;
                diagnostics.WriteLine($"Prompt {index} failed ({ex.GetType().Name}). Retry with --resume.");
            }
        }

        async Task CommitShardAsync()
        {
            if (pending.Count == 0)
                return;
            string path = Path.Combine(directory, $"batch_{shards.Count + 1:D6}.jsonl");
            await WriteDatasetAsync(path, false, async stream =>
            {
                foreach (var item in pending)
                    await stream.WriteLineAsync(item);
            }, CancellationToken.None);
            shards.Add(path);
            pending.Clear();
            bufferedChars = 0;
        }

        try
        {
            await foreach (string line in DatasetLinesAsync(sourceFile ?? input, token))
            {
                await ProcessPromptAsync(line, processed++);
                if (pending.Count == size || bufferedChars >= 4 * 1024 * 1024)
                    await CommitShardAsync();
                if (processed == maximum)
                    break;
            }
        }
        finally { await CommitShardAsync(); }

        if (!dryRun)
            await WriteDatasetAsync(combined, resume, async writer =>
            {
                foreach (string path in shards)
                {
                    using var file = File.OpenText(path);
                    await foreach (string line in DatasetLinesAsync(file, token))
                    {
                        var record = TrajectoryCodec.ParseRecord(line);
                        if (!record.ContainsKey("discarded"))
                            await writer.WriteLineAsync(codec.ReadTrajectory(record).ToJsonString().AsMemory(), token);
                    }
                }
            }, token);
        Print(new { dryRun, processed, skipped, saved, discarded, failures, shards = shards.Count, directory },
            $"{(dryRun ? "Preview" : "Generation")} — {processed} prompts, {saved} saved, {skipped} skipped, " +
            $"{discarded} discarded, {failures} failed.\n{directory}");
        return failures == 0 ? 0 : 1;
    }
}

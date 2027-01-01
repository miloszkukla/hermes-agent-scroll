using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Tools;

public sealed record ChatActivity(IReadOnlyList<PlanEntry> Plan, IReadOnlyList<BackgroundProcess> Processes)
{
    public static ChatActivity Empty { get; } = new([], []);
}

/// <summary>One instance per session. A tool omitted from Definitions also cannot be dispatched by name.</summary>
public sealed class WorkspaceTools : IDisposable, IAsyncDisposable
{
    private readonly Dictionary<string, Func<JsonElement, CancellationToken, Task<ToolResult>>> _handlers = new(StringComparer.Ordinal);
    private readonly Terminal _terminal;
    private readonly SessionTodos _todos = new();
    private readonly WorkspaceFiles? _files;
    private volatile bool _disposed;

    public MemoryStore Memory { get; }
    public SkillCatalog Skills { get; }
    public bool IsTeachingSkill { get; init; }
    internal ILibraryInbox? Inbox { get; set; }
    public IReadOnlyList<ToolDefinition> Definitions { get; }
    public IReadOnlyList<WorkspaceCheckpoint> Checkpoints => _files?.Checkpoints ?? [];

    public WorkspaceTools(string profileHome, string? workspace, ApprovalHandler? approve = null, bool supportsVision = false,
        bool checkpoints = true, DockerTerminalOptions? docker = null, SshTerminalOptions? ssh = null)
    {
        if (docker != null && ssh != null)
            throw new ArgumentException("Choose either Docker or SSH for the terminal.");
        docker?.Validate();
        ssh?.Validate();
        _terminal = new Terminal(docker, ssh);
        Memory = new MemoryStore(profileHome);
        Skills = new SkillCatalog(profileHome);
        var definitions = new List<ToolDefinition>();
        void Add(ToolDefinition tool, Func<JsonElement, CancellationToken, Task<ToolResult>> handler)
        {
            _handlers.Add(tool.Name, handler);
            definitions.Add(tool);
        }

        Add(ToolSchemas.Todos, (args, _) => Task.FromResult(_todos.Execute(args)));
        Add(ToolSchemas.ListSkills, (args, _) => Task.FromResult(Skills.ListTool(args)));
        Add(ToolSchemas.ViewSkill, (args, token) => Skills.ViewForUseAsync(args, token));
        if (approve != null)
        {
            Add(ToolSchemas.Memory, (args, token) => Memory.ExecuteAsync(args, approve, token, Inbox));
            Add(ToolSchemas.ManageSkill, (args, token) => Skills.ManageAsync(args, approve, token, IsTeachingSkill, Inbox));
        }

        if (!string.IsNullOrWhiteSpace(workspace) && Directory.Exists(workspace))
        {
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileHome)));
            var excluded = string.Equals(Path.GetFileName(parent), "profiles", StringComparison.OrdinalIgnoreCase) ? parent : profileHome;
            var scope = new FileAccessPolicy(workspace, excluded);
            var files = _files = new WorkspaceFiles(scope, checkpoints && approve != null);
            Add(ToolSchemas.Read, (args, token) => Task.FromResult(files.Read(args, token)));
            Add(ToolSchemas.Search, (args, token) => Task.FromResult(files.Search(args, token)));
            if (supportsVision)
                Add(ToolSchemas.Vision, (args, token) => Task.FromResult(WorkspaceImage.Load(scope, args, token)));
            if (approve != null)
            {
                Add(ToolSchemas.Write, (args, token) => files.EditAsync(args, false, approve, token));
                Add(ToolSchemas.Patch, (args, token) => files.EditAsync(args, true, approve, token));
                Add(ssh != null ? ToolSchemas.SshTerminal : docker == null ? ToolSchemas.Terminal : ToolSchemas.DockerTerminal,
                    (args, token) => _terminal.RunAsync(scope, args, approve, token));
                Add(ssh == null && docker == null ? ToolSchemas.Process : ToolSchemas.RemoteProcess,
                    (args, token) => _terminal.ManageAsync(args, approve, token));
            }
        }
        Definitions = definitions.AsReadOnly();
    }

    public ChatActivity Activity() => new(_todos.Snapshot(), _terminal.BackgroundJobs().Select(j => j.Summary()).ToArray());

    public void RestorePlan(SessionPlan? plan) => _todos.Restore(plan);

    private TerminalJob FindJob(string jobId) => _terminal.BackgroundJobs().FirstOrDefault(job => job.Id == jobId)
        ?? throw new KeyNotFoundException("The selected process is no longer available in this chat.");

    public (string Text, bool Truncated) ProcessOutput(string jobId) => FindJob(jobId).Output();

    public async Task StopProcessAsync(string jobId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var job = FindJob(jobId);
        job.Stop();
        await job.Completion.WaitAsync(token).ConfigureAwait(false);
    }

    public Task<ToolResult> ExecuteAsync(ToolCall call, CancellationToken cancellationToken = default)
    {
        if (_disposed || !_handlers.TryGetValue(call.Name, out var handler))
            return Task.FromResult(ToolJson.Error("Tool unavailable in this session or access mode."));
        if (string.IsNullOrWhiteSpace(call.Arguments) || call.Arguments.Length > 1_048_576)
            return Task.FromResult(ToolJson.Error("Tool arguments must be a non-empty JSON object of at most 1 MiB."));

        // Directory traversal, image decoding and local I/O must not run on the desktop dispatcher.
        return Task.Run(async () =>
        {
            try
            {
                var options = new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false };
                using var document = JsonDocument.Parse(call.Arguments, options);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return ToolJson.Error("Tool arguments must be a JSON object.");
                return await handler(document.RootElement, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return ToolJson.Error("Invalid tool arguments. Use valid JSON with unique keys.");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                UnauthorizedAccessException or InvalidOperationException or NotSupportedException or RegexMatchTimeoutException)
            {
                return ToolJson.Error(SecretRedactor.Redact(ex.Message));
            }
        }, cancellationToken);
    }

    /// <summary>Operator-only metadata for one path or all files in this chat, newest first.</summary>
    public IReadOnlyList<WorkspaceFileChange> FileHistory(string? path = null) =>
        _disposed ? [] : _files?.FileHistory(path) ?? [];

    internal T WithVersion<T>(string checkpointId, string path, int limit,
        Func<WorkspaceFileChange, ReadOnlyMemory<byte>, long, T> select) =>
        !_disposed && _files != null ? _files.WithVersion(checkpointId, path, limit, select) :
            throw new InvalidOperationException("No workspace checkpoint is available in this chat.");

    /// <summary>Review the exact historical text locally. This never grants a model read receipt.</summary>
    public Task<WorkspaceFileVersion> InspectFileAsync(string checkpointId, string path, CancellationToken token = default) =>
        Task.Run(() =>
        {
            if (_disposed || _files == null)
                throw new InvalidOperationException("No workspace checkpoint is available in this chat.");
            return _files.InspectFile(checkpointId, path, token);
        }, token);

    /// <summary>Copy an earlier version to a new workspace file after explicit local approval.</summary>
    public Task<ToolResult> SaveVersionAsync(string checkpointId, string path, string destination, ApprovalHandler approve,
        CancellationToken token = default) =>
        RunCheckpointAsync(files => files.SaveVersionAsync(checkpointId, path, destination, approve, token), token);

    /// <summary>Operator action only. The model cannot invoke restoration or access stored snapshots.</summary>
    public Task<ToolResult> UndoAsync(ApprovalHandler approve, CancellationToken cancellationToken = default) =>
        RunCheckpointAsync(files => files.RestoreAsync(null, approve, cancellationToken), cancellationToken);

    public Task<ToolResult> RestoreAsync(string checkpointId, ApprovalHandler approve, CancellationToken cancellationToken = default) =>
        RunCheckpointAsync(files => files.RestoreAsync(checkpointId ?? "", approve, cancellationToken), cancellationToken);

    private Task<ToolResult> RunCheckpointAsync(Func<WorkspaceFiles, Task<ToolResult>> action, CancellationToken token) =>
        Task.Run(async () =>
        {
            if (_disposed || _files == null)
                return new ToolResult("No workspace checkpoint is available in this chat.", true);
            try
            {
                return await action(_files).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            {
                return new ToolResult(SecretRedactor.Redact(ex.Message), true);
            }
        }, token);

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        _files?.Close();
        return new ValueTask(_terminal.ShutdownAsync());
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public string BuildSystemPrompt(bool includeMemory = true, bool includeSkills = true) =>
        BuildSystemPrompt(includeMemory, includeSkills, null);

    public string BuildSystemPrompt(bool includeMemory, bool includeSkills, Action<string>? warning)
    {
        var sections = new List<string>();
        foreach (var target in includeMemory ? new[] { "memory", "user" } : [])
        {
            var block = Memory.PromptBlock(target, warning);
            if (block.Length > 0)
                sections.Add(block);
        }

        if (includeSkills && SkillPrompt.Build(Skills.List()) is { Length: > 0 } index)
            sections.Add(index);
        return string.Join("\n\n", sections);
    }
}

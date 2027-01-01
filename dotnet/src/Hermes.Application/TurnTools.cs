using System.Text.Json;
using Hermes.A2A;
using Hermes.Board;
using Hermes.Code;
using Hermes.Context;
using Hermes.Core;
using Hermes.History;
using Hermes.Routines;
using Hermes.Mcp;
using Hermes.Runtime;
using Hermes.Storage;
using Hermes.Tools;
using Hermes.Web;

namespace Hermes.Application;

/// <summary>Tools that need the current conversation, provider, or a live operator.</summary>
internal sealed class TurnTools(
    AgentHost host, WorkspaceTools workspace, SessionInfo session, IChatProvider provider,
    Preferences settings, TurnCallbacks callbacks, AccessMode mode, bool unattended, bool workspaceOnly, McpSession mcp,
    WebTools web, A2aTools a2a, IReadOnlyList<string> knownSecrets, Action<TokenUsage> recordUsage)
{
    private static readonly ToolDefinition Clarify = new("clarify",
        "Ask the user for decisions. Provide each question separately and optional choices in preference order.",
        """{"type":"object","properties":{"questions":{"type":"array","minItems":1,"maxItems":5,"items":{"type":"object","properties":{"question":{"type":"string"},"choices":{"type":"array","items":{"type":"string"}},"multi_select":{"type":"boolean"}},"required":["question"]}}},"required":["questions"]}""");

    private static readonly ToolDefinition Cron = new("cronjob_manage",
        "Schedule a self-contained, unattended read-only prompt. Use a five-field cron, ISO timestamp or interval such as every 2h. Requires permission.",
        """{"type":"object","properties":{"action":{"type":"string","enum":["list","create","pause","resume","remove","update","cancel","run"]},"job_id":{"type":"string"},"name":{"type":"string"},"prompt":{"type":"string"},"schedule":{"type":"string"},"timezone":{"type":"string"},"repeat":{"type":"integer","minimum":1},"paused":{"type":"boolean"}},"required":["action"]}""");

    private readonly ToolBridge _catalog = Describe(settings, workspace, web, a2a,
        mcp.Definitions, mode, workspaceOnly, !unattended && callbacks.Ask != null, !unattended && callbacks.Approve != null,
        !unattended && callbacks.Desktop != null,
        workspaceOnly && session.ApiManaged && callbacks.AllowDelegation && callbacks.WorkerScope != null);

    public IReadOnlyList<ToolDefinition> Definitions => _catalog.Definitions;

    internal static ToolBridge Describe(Preferences settings, WorkspaceTools workspace, WebTools web,
        A2aTools a2a, IReadOnlyList<ToolDefinition> discovered, AccessMode mode, bool workspaceOnly, bool canAsk, bool canApprove,
        bool canUseDesktop = false, bool allowDelegation = false)
    {
        var tools = Available(settings, workspace, web, a2a, discovered, mode, workspaceOnly, canAsk, canApprove, canUseDesktop, allowDelegation);
        var deferred = settings.ToolSearch && !workspaceOnly && canApprove && mode == AccessMode.Ask
            ? tools.Where(t => Toolsets.Group(t.Name) is Toolset.Mcp or Toolset.Board).Select(t => t.Name) : [];
        return new ToolBridge(tools, settings.ContextWindow, deferred);
    }

    private static IReadOnlyList<ToolDefinition> Available(Preferences settings, WorkspaceTools workspace, WebTools web,
        A2aTools a2a, IReadOnlyList<ToolDefinition> discovered, AccessMode mode, bool workspaceOnly, bool canAsk, bool canApprove,
        bool canUseDesktop, bool allowDelegation) => mode == AccessMode.Chat ? [] : Filter(settings,
        workspaceOnly ?
    [
        .. workspace.Definitions.Where(t => t.Name is "read_file" or "search_files" or "write_file" or "patch" ||
            canAsk && t.Name == "todo_list" && workspace.Definitions.Any(d => d.Name == "read_file")),
        .. canAsk ? new[] { Clarify } : [],
        .. allowDelegation && canApprove && mode == AccessMode.Ask && settings.SubagentLimit > 0 &&
            settings.Allows(Toolset.Files) && workspace.Definitions.Any(d => d.Name == "read_file")
            ? new[] { DelegatedTasks.Definition(settings.SubagentLimit) } : []
    ] :
    [
        .. workspace.Definitions,
        .. discovered,
        .. web.Definitions,
        .. a2a.Definitions,
        .. canApprove && mode == AccessMode.Ask && settings.Images != null
            ? new[] { Hermes.Images.ImageGenerator.Definition } : [],
        .. canApprove && mode == AccessMode.Ask ? BoardTools.Definitions : [],
        .. canApprove && canUseDesktop && mode == AccessMode.Ask ? DesktopTools.Definitions : [],
        .. canAsk ? new[] { Clarify } : [],
        .. canApprove && mode == AccessMode.Ask ? new[] { SessionSearch.DefinitionFor(settings.RecallSummaries), Cron } : [],
        .. canApprove && mode == AccessMode.Ask && settings.SubagentLimit > 0
            ? new[] { DelegatedTasks.Definition(settings.SubagentLimit) } : []
    ], !workspaceOnly && mode == AccessMode.Ask && canApprove);

    private static IReadOnlyList<ToolDefinition> Filter(Preferences settings, ToolDefinition[] available, bool interactiveProject)
    {
        var tools = available.Where(t => settings.Allows(t.Name)).ToList();
        if (interactiveProject && settings is { Code: { } options, Docker: null, Ssh: null } &&
            tools.Any(t => t.Name == "terminal"))
            tools.Add(CodeTool.Definition(options, tools));
        return tools;
    }

    public async Task<ToolResult> ExecuteAsync(ToolCall call, CancellationToken token)
    {
        if (!Definitions.Any(d => d.Name == call.Name)) return new("Tool disabled in this session.", true);
        return ToolBridge.HasTool(call.Name)
            ? await _catalog.ExecuteAsync(call, ExecuteAvailableAsync, token).ConfigureAwait(false)
            : await ExecuteAvailableAsync(call, token).ConfigureAwait(false);
    }

    private async Task<ToolResult> ExecuteAvailableAsync(ToolCall call, CancellationToken token)
    {
        if (!_catalog.Available.Any(d => d.Name == call.Name)) return new("Tool disabled in this session.", true);
        if (mcp.HasTool(call.Name)) return await mcp.ExecuteAsync(call, token).ConfigureAwait(false);
        if (web.HasTool(call.Name)) return await web.ExecuteAsync(call, token).ConfigureAwait(false);
        if (a2a.HasTool(call.Name)) return await a2a.ExecuteAsync(call, token).ConfigureAwait(false);
        if (Toolsets.Group(call.Name) == Toolset.Desktop)
            return await DesktopTools.ExecuteAsync(call, session.Id, settings, callbacks, token).ConfigureAwait(false);
        if (call.Name == "execute_code" && settings.Code != null && session.Workspace != null)
            return await CodeTool.ExecuteAsync(settings.Code, host.Profile.Home, session.Workspace, call,
                _catalog.Available, ExecuteAvailableAsync, callbacks.Approve, knownSecrets, token).ConfigureAwait(false);
        if (call.Name == "image_generate" && settings.Images != null)
            return await host.Images.ExecuteAsync(settings.Images, call, callbacks.Approve, token).ConfigureAwait(false);
        if (BoardTools.HasTool(call.Name)) return await BoardTools.ExecuteAsync(host.Board, call, callbacks.Approve, token).ConfigureAwait(false);
        if (call.Name is not ("session_search" or "clarify" or "delegate_task" or "cronjob_manage"))
            return await workspace.ExecuteAsync(call, token).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments);
            var args = doc.RootElement;
            if (call.Name == "clarify") return await AskAsync(args, token).ConfigureAwait(false);
            if (call.Name == "delegate_task") return await DelegateAsync(args, token).ConfigureAwait(false);
            var label = call.Name switch
            {
                "session_search" => "Read earlier conversations from this agent",
                _ => "Manage this agent’s scheduled routines"
            };
            var details = JsonSerializer.Serialize(args, new JsonSerializerOptions { WriteIndented = true });
            if (call.Name == "cronjob_manage" && Field(args, "action") is "create" or "update")
                details += $"\n\nWorkspace: {session.Workspace ?? "none"}\nFuture runs may incur provider fees.";
            if (callbacks.Approve is null || !await callbacks.Approve(new(call.Name, label, details), token).ConfigureAwait(false))
                return new("The user declined. Do not retry.", true);
            token.ThrowIfCancellationRequested();
            return call.Name switch
            {
                "session_search" => await SessionSearch.ExecuteAsync(host.Store, session.Id, args,
                    settings.RecallSummaries ? provider : null, callbacks.Approve, recordUsage, knownSecrets, token,
                    settings.ContextWindow - settings.OutputTokens).ConfigureAwait(false),
                _ => await ManageAsync(args, token).ConfigureAwait(false)
            };
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            return new("Invalid arguments or unknown item. Check the tool parameters and try again.", true);
        }
    }

    private static string? Field(JsonElement args, string name) =>
        args.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static string Require(JsonElement args, string name) =>
        Field(args, name) is { Length: > 0 } value ? value : throw new ArgumentException(name);

    private static ToolResult Result(object data)
    {
        var text = SecretRedactor.Redact(JsonSerializer.Serialize(data));
        return new(text.Length > 24000 ? text[..24000] + "\n[Output truncated]" : text);
    }

    private async Task<ToolResult> AskAsync(JsonElement args, CancellationToken token)
    {
        var questions = args.GetProperty("questions");
        if (questions.GetArrayLength() is < 1 or > 5 || callbacks.Ask == null)
            return new("Use one to five questions with an interactive user.", true);
        var responses = new List<object>();
        foreach (var item in questions.EnumerateArray())
        {
            var question = Require(item, "question");
            string[] choices = item.TryGetProperty("choices", out var options)
                ? options.EnumerateArray().Take(10).Select(c => c.GetString() ?? "").ToArray() : [];
            var multiple = item.TryGetProperty("multi_select", out var multi) && multi.ValueKind == JsonValueKind.True;
            var answer = await callbacks.Ask(new(question, choices, multiple), token).ConfigureAwait(false);
            responses.Add(new { question, status = answer == null ? "skipped" : "answered", user_response = answer });
        }
        return Result(new { responses, outcome = "submitted" });
    }

    private async Task<ToolResult> DelegateAsync(JsonElement args, CancellationToken token)
    {
        if (host.Pause.IsPaused) return new("New work is paused. Do not retry.", true);
        // Pin only the selected credentials before approval. A shared workspace uses the parent provider.
        var route = workspaceOnly ? null : settings.Subagents?.Settings();
        ProviderOptions? pinned = null;
        try { pinned = route?.Provider(); }
        catch (InvalidOperationException) { } // An unavailable route settles each approved task as failed.
        var secrets = knownSecrets.Append(pinned?.ApiKey).OfType<string>().Where(value => value.Length > 0)
            .SelectMany(value => new[] { value, JsonSerializer.Serialize(value)[1..^1] }).Distinct().ToArray();
        IReadOnlyList<DelegatedTask> tasks;
        try { tasks = DelegatedTasks.Parse(args, settings.SubagentLimit, secrets); }
        catch (ArgumentException error) { return new(error.Message, true); }

        var model = route?.Model ?? (string.IsNullOrWhiteSpace(session.Model) ? settings.Model : session.Model);
        var location = settings.Allows(Toolset.Files) ? session.Workspace : null;
        var endpoint = workspaceOnly ? "Selected parent provider" : route?.BaseUrl ?? settings.BaseUrl;
        var permitted = tasks.Select(task => task with
        {
            Tools = DelegatedTasks.ReadOnlyTools(settings, workspace, task).Select(d => d.Name).ToArray()
        }).ToArray();
        var details = SecretRedactor.Redact($"Model: {model}\nEndpoint: {endpoint}\nWorkspace: {location ?? "none"}" +
            $"\nMaximum tool rounds per subagent: {settings.SubagentIterations}\nAdditional provider charges may apply.", secrets);
        details += "\n\n" + JsonSerializer.Serialize(new { tasks = permitted }, new JsonSerializerOptions
        {
            WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        const string label = "Start additional model calls with read-only workspace access";
        if (callbacks.Approve == null || !await callbacks.Approve(new("delegate_task", label, details), token).ConfigureAwait(false))
            return new("The user declined. Do not retry.", true);
        token.ThrowIfCancellationRequested();
        try
        {
            return await host.RunWorkersAsync(session, permitted, settings, route, pinned, provider, callbacks, secrets,
                model, workspaceOnly ? callbacks.WorkerScope : null, token).ConfigureAwait(false);
        }
        catch (DispatchPausedException) { return new("New work is paused. Do not retry.", true); }
    }

    private async Task<ToolResult> ManageAsync(JsonElement args, CancellationToken token)
    {
        var scheduler = host.Routines;
        var action = Require(args, "action");
        if (action == "list")
            return Result(scheduler.List().Where(r => r.Draft.Delivery == null)
                .Select(r => new { job_id = r.Id, name = r.Name, schedule = r.Schedule, paused = r.Paused, next = r.NextRunAt }));
        int? repeat = args.TryGetProperty("repeat", out var count) ? count.GetInt32() : null;
        if (action == "create")
        {
            var prompt = Require(args, "prompt");
            var item = scheduler.Create(new RoutineDraft(Field(args, "name") ?? AgentHost.TitleFrom(prompt),
                prompt, Require(args, "schedule"), Field(args, "timezone"),
                args.TryGetProperty("paused", out var paused) && paused.ValueKind == JsonValueKind.True,
                repeat, Workspace: session.Workspace));
            return Result(new { job_id = item.Id, next = item.NextRunAt });
        }
        var id = Require(args, "job_id");
        var routine = scheduler.Get(id) ?? throw new KeyNotFoundException();
        if (routine.Draft.Delivery != null)
            return new("Only the operator can manage routines with external report delivery.", true);
        switch (action)
        {
            case "pause": scheduler.Pause(id, routine.Draft); break;
            case "resume": scheduler.Resume(id, routine.Draft); break;
            case "remove": scheduler.Delete(id, routine.Draft); break;
            case "cancel": return Result(new { cancelled = scheduler.Cancel(id, routine.Draft) });
            case "run": return Result(await scheduler.RunNowAsync(id, token, Field(args, "prompt"), routine.Draft).ConfigureAwait(false));
            case "update":
                scheduler.Update(id, routine.Draft with
                {
                    Name = Field(args, "name") ?? routine.Name, Schedule = Field(args, "schedule") ?? routine.Schedule,
                    TimeZone = Field(args, "timezone") ?? routine.TimeZone, Prompt = Field(args, "prompt") ?? routine.Prompt,
                    Repeat = repeat ?? routine.Draft.Repeat
                }, repeatSpecified: repeat.HasValue, expected: routine.Draft);
                break;
            default: throw new ArgumentException("action");
        }
        return Result(new { success = true, job_id = id });
    }
}

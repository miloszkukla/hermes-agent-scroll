using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private sealed class ProjectProposal(string markdown, ApprovalHandler? confirm, Action verify)
    {
        internal string Markdown { get; } = markdown;
        internal ApprovalHandler? Confirm { get; } = confirm;
        internal Action Verify { get; } = verify;
    }

    private FileStream BeginProjectInspection(string sessionId, TurnCallbacks callbacks,
        [NotNull] ref string? task, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(callbacks);
        task = task?.Trim() ?? "";
        if (task.Length > 16000 || WorkspaceReferences.HasHiddenControls(task) || WorkspaceReferences.HasReferences(task))
            throw new ArgumentException("Enter a plain-text task of up to 16,000 characters. Name project files by relative path.");
        Pause.EnsureRunning();
        return Claim(sessionId);
    }

    private void CheckProjectSession(SideQuestionSnapshot snapshot)
    {
        var chat = snapshot.Session;
        if (chat.Archived || chat.Workspace is not { } workspace || !Path.IsPathFullyQualified(workspace))
            throw new InvalidOperationException("Select an active private chat with a local project first.");
        if (snapshot.Route?.Origin.StartsWith("Local GGUF · ", StringComparison.Ordinal) == true)
            throw new InvalidOperationException("Project inspection is unavailable for local GGUF chats.");
        if (Store.QueuedInputs(chat.Id).Count != 0)
            throw new InvalidOperationException("Review the pending queue before inspecting this project.");
        RequireLocalFiles(Settings);
    }

    private static void RequireLocalFiles(Preferences settings)
    {
        if (settings.Access == AccessMode.Chat || !settings.Allows(Toolset.Files) || settings.Ssh != null || settings.Docker != null)
            throw new InvalidOperationException("Choose a local project, enable files and use Read only or Ask mode.");
    }

    // Keep this reader separate from the conversation's workspace tools and retained undo history.
    private async Task<ProjectProposal> InspectProjectAsync(SideQuestionSnapshot snapshot, string task,
        TurnCallbacks callbacks, CancellationToken token, string? modelOverride, AgentsFile? guidance = null)
    {
        var chat = snapshot.Session;
        string sessionId = chat.Id;
        string workspace = chat.Workspace!;
        var identity = FileAccessPolicy.Stamp(workspace, directory: true);
        var provider = Provider(modelOverride ?? chat.Model, out var settings, out var secrets, out var primary, chat);
        RequireLocalFiles(settings);
        if (string.IsNullOrWhiteSpace(primary.Model) || primary.Model.Length > 512 || WorkspaceReferences.HasHiddenControls(primary.Model))
            throw new InvalidOperationException("Choose a model before inspecting a project.");
        var masks = secrets.SelectMany(value => new[] { value, JsonSerializer.Serialize(value)[1..^1] }).Distinct().ToArray();
        if (SecretRedactor.Redact(task, masks) != task)
            throw new ArgumentException("Remove sensitive values from the task before sending it to the model.");

        using var reader = new WorkspaceTools(Profile.Home, workspace, checkpoints: false);
        var definitions = reader.Definitions.Where(d => (d.Name is "read_file" or "search_files") && settings.Allows(d.Name)).ToArray();
        if (definitions.Length == 0) throw new InvalidOperationException("The selected project cannot be read.");
        var compressor = new ContextCompressor(settings.ContextWindow, settings.OutputTokens,
            ContextCompressor.EstimateTools(definitions)) { KnownSecrets = masks };
        ChatMessage[] history;
        if (guidance == null)
        {
            string goal = "\nTask to plan\n" + (task.Length != 0 ? task : "Infer the task from the conversation, or ask what to plan.");
            int budget = compressor.InputWindow - 128 - ContextCompressor.EstimateTokens(
                [new("system", PlanningInstructions), new("user", goal)]);
            if (budget < 0) throw new ArgumentException("Shorten the task or select a model with a larger context window.");
            var recent = SideQuestionText.RecentTranscript(snapshot, masks, budget, token);
            history = [new("system", PlanningInstructions), new("user", "[/plan]\n" + recent + goal)];
        }
        else
        {
            VerifyDestination();
            history = await ProjectInstructionPromptAsync(guidance, task, primary, callbacks.Approve,
                compressor.InputWindow, masks, token).ConfigureAwait(false);
        }

        void VerifyDestination()
        {
            token.ThrowIfCancellationRequested();
            var current = Store.Get(sessionId);
            if (current is not { Archived: false, ApiManaged: false } || current.Workspace != workspace ||
                current.Model != chat.Model || current.MessageCount != chat.MessageCount || Store.QueuedInputs(sessionId).Count != 0 ||
                FileAccessPolicy.Stamp(workspace, directory: true) != identity)
                throw new InvalidOperationException("The conversation or project changed. Review it before trying again.");
            lock (_settingsLock)
            {
                if (_settings with { LastSession = settings.LastSession } != settings ||
                    Profile.Load() with { LastSession = _persisted.LastSession } != _persisted ||
                    _settings.Provider(_temporaryKey, primary.Model) != primary ||
                    !secrets.SequenceEqual(KnownSecrets(_settings, primary.ApiKey)))
                    throw new InvalidOperationException("Provider or access settings changed. Review them before trying again.");
                CheckDestination(current);
            }
        }

        int inspected = 0;
        async Task<ToolResult> Execute(ToolCall call, CancellationToken ct)
        {
            VerifyDestination();
            guidance?.Verify();
            var value = await DelegatedTasks.ExecuteAsync(reader, definitions, call, ct, masks).ConfigureAwait(false);
            if (!value.IsError) Interlocked.Increment(ref inspected);
            return value;
        }

        Task<IReadOnlyList<ChatMessage>> Select(IReadOnlyList<ChatMessage> rows, CancellationToken ct)
        {
            VerifyDestination();
            guidance?.Verify();
            return compressor.SelectAsync(rows, ct);
        }

        void Charge(TokenUsage usage)
        {
            Store.AddUsage(sessionId, usage.InputTokens, usage.OutputTokens, primary.Model, usage.CachedTokens);
            callbacks.Usage?.Invoke(usage);
        }

        bool wrapUp = false;
        Pause.EnsureRunning();
        var reply = await new AgentLoop(provider).RunAsync(history, definitions, Execute, _ => Task.CompletedTask,
            _ => { }, Select, Charge, Math.Min(8, settings.MaxIterations), token,
            onWrapUp: () => wrapUp = true).ConfigureAwait(false);
        VerifyDestination();
        guidance?.Verify();
        if (reply.IsError || reply.Attachments is { Count: > 0 } || reply.ToolCalls is { Count: > 0 } ||
            string.IsNullOrWhiteSpace(reply.Content) || reply.Content.Length > PlanFileWriter.MaxBytes ||
            new UTF8Encoding(false, true).GetByteCount(reply.Content) > PlanFileWriter.MaxBytes ||
            WorkspaceReferences.HasHiddenControls(reply.Content) || SecretRedactor.Redact(reply.Content, masks) != reply.Content)
            throw new InvalidDataException("The response contained incomplete, sensitive or unsupported text. Nothing was saved.");
        if (guidance != null && (wrapUp || inspected == 0))
            throw new InvalidDataException("The model did not complete a project inspection. No instructions were saved.");
        if (wrapUp) callbacks.Warning?.Invoke("The planning limit was reached. Review this partial response before trying again.");
        return new(reply.Content.Trim(), !wrapUp && settings.Access == AccessMode.Ask && callbacks.Approve != null
            ? Approve : null, VerifyDestination);

        async Task<bool> Approve(ApprovalRequest request, CancellationToken ct)
        {
            if (!await callbacks.Approve!(request, ct).ConfigureAwait(false)) return false;
            VerifyDestination();
            return true;
        }
    }
}

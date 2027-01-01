using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task ProjectCommandAsync(Conversation chat, string command, string task, CancellationToken token)
    {
        bool initialize = command == "/init";
        if (!CanReviewLocalInput || !LocalTerminal || _editor?.RestoredSteering == true)
            throw new InvalidOperationException($"Use {command} in an interactive private local project chat.");
        if (StagedItems(chat) != null)
            throw new InvalidOperationException($"Send or detach pending files and skills before using {command}.");
        if (chat.Held != null || chat.ReferenceDraft != null)
            throw new InvalidOperationException($"Resolve the pending /draft before using {command}.");
        if (chat.Session != null && _host.Store.QueuedInputs(chat.Session.Id).Count > 0)
            throw new InvalidOperationException($"Review the pending queue with /q before using {command}.");
        if (!initialize && task.Length == 0 && chat.Session == null)
        {
            output.WriteLine("What would you like to plan? Use /plan TASK in a selected project.");
            return;
        }

        var settings = _host.Settings;
        if (!chat.SelectedWorkspace || chat.Workspace == null || settings.Access == AccessMode.Chat ||
            !settings.Allows(Toolset.Files) || settings.Ssh != null || settings.Docker != null)
            throw new InvalidOperationException("Select /workspace DIR in a private local chat with file access in Read only or Ask mode.");
        if (task.Length > 16_000 || WorkspaceReferences.HasReferences(task))
            throw new ArgumentException("Enter a plain-text task of up to 16,000 characters. Name project files by relative path.");
        _host.Pause.EnsureRunning();
        chat.Session ??= _host.CreateChat(_args.Get("name"), chat.Workspace, chat.Model);
        string id = chat.Session.Id;
        if (_host.Store.Get(id)?.Workspace != chat.Workspace)
            throw new InvalidOperationException("The selected project changed. Resume the chat before continuing.");
        Task<bool> Review(ApprovalRequest request, CancellationToken ct) =>
            request.ToolName == "save_plan" ? ApproveTerminalSelectionAsync(request, ct) : Task.FromResult(false);

        await RunTurnAsync(id, chat.Model ?? chat.Session.Model ?? settings.Model, async (callbacks, ct) =>
        {
            if (initialize) return await InitializeProjectAsync(id, task, chat.Model, callbacks, ct);
            diagnostics.WriteLine("Planning with read-only project tools…");
            var result = await _host.PlanAsync(id, task, callbacks with { Approve = Review }, ct, chat.Model);
            if (result.Clarification) return result.Markdown;
            if (result.Path != null) return "Saved plan   " + result.Path;
            diagnostics.WriteLine("Plan preview. No file was saved.");
            return result.Markdown;
        }, chat.First, token);
        chat.First = false;
    }

    private async Task<string> InitializeProjectAsync(string id, string notes, string? model,
        TurnCallbacks callbacks, CancellationToken token)
    {
        bool inspected = false;
        async Task<bool> Review(ApprovalRequest request, CancellationToken ct)
        {
            if (request.ToolName == "inspect_project" && !inspected)
            {
                inspected = await ApproveTerminalSelectionAsync(request, ct);
                return inspected;
            }
            return inspected && request.ToolName == "save_instructions" &&
                await ApproveTerminalSelectionAsync(request, ct);
        }

        try
        {
            var result = await _host.InitializeProjectAsync(id, notes, callbacks with { Approve = Review }, token, model);
            if (!result.Changed) return "AGENTS.md is unchanged.";
            if (result.Path != null) return (result.Existing ? "Updated   " : "Created   ") + result.Path +
                "\nStart a new chat in this project with project instructions enabled to use the saved guidance.";
            diagnostics.WriteLine("AGENTS.md preview. No file was saved.");
            return result.Markdown;
        }
        catch (ProjectInspectionDeclinedException) { return "Project inspection declined. Nothing was sent or saved."; }
    }
}

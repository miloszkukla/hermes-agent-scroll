using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    // Only the opening skeleton is written to the transcript. The final request gets a fresh,
    // profile-scoped memory block and guidance for the actual tools offered on this turn.
    private sealed record PreparedPrompt(string Stored, string Effective, PromptPolicy? Enrollment);

    private PreparedPrompt? PrepareConversationPrompt(ContextSnapshot? snapshot, string? workspace, Preferences settings,
        AccessMode mode, IReadOnlyList<ToolDefinition> tools, string[] secrets, bool workspaceOnly,
        bool unattended = false, bool preview = false, Action<string>? warning = null)
    {
        var first = snapshot?.Active.FirstOrDefault();
        bool opening = first?.Role is not ("system" or "developer");
        var trusted = workspaceOnly || unattended ? null : snapshot?.Prompt;
        if (!opening && trusted == null) return null;

        bool local = !workspaceOnly && !unattended && mode != AccessMode.Chat && settings.Access != AccessMode.Chat &&
            snapshot?.Session.ApiManaged != true;
        bool skills = !workspaceOnly && settings.Allows(Toolset.Skills) && tools.Any(tool => tool.Name == "skill_view");
        bool projects = !workspaceOnly && settings.ReadProjectFiles && mode != AccessMode.Chat && workspace != null;
        var enrollment = first == null && local && (snapshot == null || snapshot.Session is { ParentId: null, MessageCount: 0 })
            ? new PromptPolicy(settings.Allows(Toolset.Memory), skills, projects) : null;
        var policy = enrollment ?? trusted?.Policy;
        string stored;
        if (opening || (trusted?.RefreshDue == true && local && !preview))
        {
            stored = SystemPromptBuilder.Build(mode == AccessMode.Chat ? null : workspace,
                systemPrompt: workspaceOnly || string.IsNullOrWhiteSpace(settings.Instructions) ? null : settings.Instructions,
                skills: skills && policy?.Skills != false ? Library.BuildSystemPrompt(includeMemory: false) : null,
                home: workspaceOnly ? null : Profile.Home, contextWindow: settings.ContextWindow,
                includeProjectFiles: !preview && projects && policy?.ProjectFiles != false,
                startedAt: snapshot?.Session.CreatedAt.ToLocalTime(), tools: tools);
            if (!opening) Store.RefreshPrompt(snapshot!.Session.Id, first!.Sequence, trusted!.Generation, stored);
        }
        else stored = trusted?.Content ?? first!.Content;

        string? notes = local && policy?.Memory == true && settings.Allows(Toolset.Memory)
            ? SecretRedactor.Redact(Library.BuildSystemPrompt(includeMemory: true, includeSkills: false, warning), secrets) : null;
        var effective = policy == null ? stored : SystemPromptBuilder.WithLiveContext(stored, tools, notes);
        return new PreparedPrompt(stored, effective, enrollment);
    }
}

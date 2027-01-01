using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    // Commands, aliases and retired names in hermes_cli/commands.py at 3adeaf68 (MIT, Nous Research),
    // followed by the additional native desktop and terminal controls.
    public static IReadOnlyList<string> ReservedBundleCommands { get; } = Array.AsReadOnly("""
        agents approvals approve autoprune backup battery bg billing blueprint bp branch browser btw
        bundles busy clear codex-runtime commands compact compose compress config context copy cron
        ctx curator debug deny diff discard egress exit export fast focus footer fork gateway
        generate-pet goal handoff hatch hb heartbeat help history image import indicator init insights
        journey kanban learn learning login loop mcp memory memory-graph moa model mute new palette
        paste pause personality pet plan platform platforms plugins proactive profile prompt q queue
        quit reasoning redraw refine reload reload-mcp reload-skills reset restart resume retry review
        rewind rollback s save sb session sessions set-home sethome skills skin snap snapshot start
        status statusbar steer stop subgoal subscription suggest suggestions switch tasks timestamps
        title tools toolsets topic topup ts undo update upgrade usage v verbose version voice wake
        whoami worktree yolo
        activity api attach background board bundle cancel cd checkpoint-diff checkpoints continue
        codex controls detach draft file-history hub images inbox list live local messaging models pin processes
        compare-retained forget-retained retain-version retained save-retained
        project projects recall rename restore routines save-version search settings skill soul
        sources split starmap theme unpin webhooks workspace
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public SkillBundleCatalog Bundles { get; }

    internal static SkillBundleCatalog CreatePortableBundleCatalog(string profileHome, Preferences settings) =>
        new(profileHome, ReservedBundleCommands, () => BundleMasks(KnownSecrets(settings, null)));

    private static string[] BundleMasks(IEnumerable<string> values) =>
        values.SelectMany(value => new[] { value, System.Text.Json.JsonSerializer.Serialize(value)[1..^1] })
            .Distinct(StringComparer.Ordinal).ToArray();

    private string[] BundleSecrets()
    {
        lock (_settingsLock)
            return BundleMasks(KnownSecrets(_settings, _temporaryKey).Concat(KnownSecrets(_persisted, null))
                .Concat(KnownSecrets(Profile.Load(), null)));
    }

    internal readonly record struct BundleLocation(FileAccessPolicy.FileStamp Stamp, (long, uint) Birth);

    internal sealed class BundleApproval(SkillBundleInvocation invocation, SessionInfo? session, SessionRoute route,
        BundleLocation? folder, Preferences persisted)
    {
        internal SkillBundleInvocation Invocation { get; } = invocation;
        internal SessionInfo? Session { get; } = session;
        internal SessionRoute Route { get; } = route;
        internal BundleLocation? Folder { get; } = folder;
        internal Preferences Persisted { get; } = persisted;
        internal DateTimeOffset ApprovedAt { get; } = DateTimeOffset.UtcNow;
    }

    private static BundleLocation? BundleFolder(string? workspace)
    {
        if (workspace == null) return null;
        if (!Path.IsPathFullyQualified(workspace))
            throw new InvalidOperationException("Choose an absolute workspace folder before using a skill bundle.");
        FileAccessPolicy.RejectLinkedAncestors(workspace);
        return new(FileAccessPolicy.Stamp(workspace, directory: true), FileAccessPolicy.DirectoryBirth(workspace));
    }

    private static void RequireSkills(Preferences settings)
    {
        if (settings.Access == AccessMode.Chat || !settings.Allows(Toolset.Skills))
            throw new InvalidOperationException("Enable Skills and select Ask or ReadOnly access to use a skill bundle.");
    }

    /// <summary>Review one literal private chat submission. A new chat may be created only after consent.</summary>
    public async Task<ReviewedWorkspaceInput?> ReviewBundleAsync(string? sessionId, string name, string instruction,
        string? draftWorkspace, string? model, ApprovalHandler approval, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(approval);
        token.ThrowIfCancellationRequested();
        Pause.EnsureRunning();
        SessionInfo? prior = null;
        Preferences settings, persisted;
        ProviderOptions provider;
        SessionRoute route;
        lock (_settingsLock)
        {
            settings = _settings;
            persisted = _persisted;
            RequireSkills(settings);
            RequireSkills(persisted);
            if (Profile.Load() with { LastSession = persisted.LastSession } != persisted) throw BundleChanged();
            route = RouteFor(settings);
            if (sessionId != null)
            {
                var destination = Store.Destination(sessionId);
                prior = destination.Session;
                if (prior.Archived || prior.ApiManaged || ChatInUse(sessionId) || _localChat?.SessionId == sessionId)
                    throw new InvalidOperationException("Choose an idle private profile chat to use a skill bundle.");
                if (destination.Route != route) throw RouteChanged();
                CheckBundleQueue(sessionId);
            }
            var selected = model ?? prior?.Model ?? settings.Model;
            if (string.IsNullOrWhiteSpace(selected) || selected.Length > 512 || selected.Any(char.IsControl))
                throw new InvalidOperationException("Choose a model before using a skill bundle.");
            provider = settings.Provider(_temporaryKey, selected);
            _ = ClientFor(provider);
        }
        var workspace = prior == null ? draftWorkspace : prior.Workspace;
        var folder = BundleFolder(workspace);
        var invocation = Bundles.ReviewInvocation(name, instruction);
        // Keep full source out of derived titles, searches for repeat tasks and other attached-context projections.
        var message = "Skill bundle · " + invocation.Bundle.Name + AttachedContext.Marker + invocation.Prompt;
        static string Members(IReadOnlyList<string> names) => names.Count == 0 ? "None" : string.Join(", ", names);
        var details = $"Profile   {Profile.Name}\nModel   {provider.Model}\nEndpoint   {provider.BaseUrl}\nProtocol   {provider.Kind}\n" +
            $"Access   {settings.Access}\nDisabled toolsets   {settings.DisabledToolsets}\nWorkspace   {workspace ?? "None"}\n" +
            $"Loaded   {Members(invocation.Loaded)}\nMissing   {Members(invocation.Missing)}\nDisabled   {Members(invocation.Disabled)}\n\n" +
            "This sends the following literal message and saves it in this private chat. Model charges may apply. " +
            "No file references or commands will be expanded. Normal tool approvals still apply.\n\n" + message;
        if (WorkspaceReferences.HasHiddenControls(details) || SecretRedactor.Redact(details, BundleSecrets()) != details ||
            workspace?.Any(char.IsControl) == true || provider.BaseUrl.Any(char.IsControl))
            throw new InvalidDataException("Remove sensitive values and hidden controls before using this bundle.");
        token.ThrowIfCancellationRequested();
        var request = new ApprovalRequest("skill_bundle", "Send this skill bundle?", details);
        if (!await approval(request, token).ConfigureAwait(false)) return null;

        var review = new ReviewedWorkspaceInput(this, settings, provider, sessionId, workspace,
            prior == null ? provider.Model : prior.Model, message)
        {
            Bundle = new(invocation, prior, route, folder, persisted)
        };
        token.ThrowIfCancellationRequested();
        lock (_settingsLock)
        {
            if (sessionId != null && ChatInUse(sessionId)) throw BundleChanged();
            // The desktop may autosave the composer while consent is open. CheckBundle
            // compares every other field with the original snapshot, including the revision.
            CheckBundle(review, prior == null ? null : Store.Get(prior.Id) ?? throw BundleChanged(), provider, message);
        }
        return review;
    }

    private void CheckBundleQueue(string id)
    {
        if (Store.QueuedInputs(id).Count != 0)
            throw new InvalidOperationException("Resolve the pending queue before using a skill bundle.");
    }

    private static InvalidOperationException BundleChanged() => new(
        "The selected chat, workspace, profile or provider changed. Review the skill bundle again.");

    // Called after consent and again during admission, while holding the settings lock.
    private void CheckBundle(ReviewedWorkspaceInput review, SessionInfo? session, ProviderOptions provider, string text)
    {
        Pause.EnsureRunning();
        var bundle = review.Bundle!;
        CheckWorkspaceInput(review, session, provider, text);
        if (_persisted with { LastSession = bundle.Persisted.LastSession } != bundle.Persisted ||
            BundleFolder(review.Workspace) != bundle.Folder || RouteFor(_settings) != bundle.Route)
            throw BundleChanged();
        if (session != null)
        {
            var current = Store.Destination(session.Id);
            CheckBundleQueue(session.Id);
            // The clients may have saved the visible composer after review. Its contents are never sent here.
            if (current.Session != session || current.Route != bundle.Route || _localChat?.SessionId == session.Id ||
                (bundle.Session == null ? session.CreatedAt < bundle.ApprovedAt || session.ParentId != null :
                    bundle.Session with { Draft = session.Draft } != session))
                throw BundleChanged();
        }
        _ = Bundles.CheckInvocation(bundle.Invocation);
    }

    private IReadOnlyList<ChatMessage> AppendBundle(ReviewedWorkspaceInput review, SessionInfo session,
        ProviderOptions provider, string text, IReadOnlyList<ToolDefinition> tools, IReadOnlyList<ChatMessage> messages,
        PromptPolicy? policy, string? title, CancellationToken token)
    {
        lock (_settingsLock)
        {
            if (!tools.Any(tool => tool.Name == "skill_view")) throw BundleChanged();
            CheckBundle(review, session, provider, text);
            token.ThrowIfCancellationRequested();
            return Store.AppendBatch(session.Id, messages, null, policy, title, session, review.Bundle!.Route);
        }
    }
}

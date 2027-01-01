using System.Globalization;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application;

/// <summary>A frozen, private picker entry. Its guard is meaningful only on the originating host.</summary>
public sealed class SessionChoice
{
    internal ChatSelection State { get; }

    internal SessionChoice(ChatSelection state) => State = state;

    public string Id => State.Id;
    public string Title => State.Title;
    public string? Workspace => State.Workspace;
    public string? Model => State.Model;
    public DateTimeOffset CreatedAt => State.CreatedAt;
    public DateTimeOffset UpdatedAt => State.UpdatedAt;
    public bool Pinned => State.Pinned;
    public int MessageCount => State.MessageCount;
}

public sealed partial class AgentHost
{
    public SessionSelector Sessions => new(this);

    internal SessionInfo NewSelected(string? title, string? workspace, string? model, string? draft, bool openExisting,
        bool interactive = false)
    {
        var settings = Settings;
        return Store.CreatePrivate(title, workspace, model ?? settings.Model, RouteFor(settings), draft, openExisting, interactive);
    }

    internal FileStream ClaimSelected(string id) => Claim(id);
}

/// <summary>Shared, non-interactive operations for private chat commands and pickers.</summary>
public sealed class SessionSelector(AgentHost host)
{
    public static string ValidateTitle(string value) => SessionTitles.Validate(value);
    public static string? BranchTitle(string? argument) => SessionTitles.BranchTitle(argument);

    public SessionInfo New(string? title = null, string? workspace = null, string? model = null, string? draft = null) =>
        host.NewSelected(title, workspace, model, draft, false);

    /// <summary>Use only when the operator creates a private chat at the local prompt.</summary>
    public SessionInfo NewInteractive(string? title = null, string? workspace = null, string? model = null, string? draft = null) =>
        host.NewSelected(title, workspace, model, draft, false, interactive: true);

    public SessionInfo OpenOrCreate(string title, string? workspace = null, string? model = null) =>
        host.NewSelected(ValidateTitle(title), workspace, model, null, true);

    public SessionInfo Rename(SessionChoice choice, string title)
    {
        using var lease = host.ClaimSelected(choice.Id);
        return host.Store.RenamePrivate(choice.State, title);
    }

    public SessionInfo Branch(SessionChoice choice, string? title = null)
    {
        using var lease = host.ClaimSelected(choice.Id);
        return host.Store.BranchPrivate(choice.State, title);
    }

    /// <summary>Explicit administrative copy, including a local private copy of a shared session.</summary>
    public SessionInfo Branch(string id, long? throughSequence, string? title = null)
    {
        using var lease = host.ClaimSelected(id);
        return host.Store.BranchPrivate(id, throughSequence, title);
    }

    public SessionInfo Open(SessionChoice choice) => host.Store.OpenPrivate(choice.State);

    public SessionChoice Capture(string id) => new(host.Store.SelectPrivate(id, exact: true));

    public SessionChoice ResolveId(string id) => new(host.Store.SelectPrivate(Unwrap(id), idOnly: true));

    public SessionChoice ResolveTitle(string title) => new(host.Store.SelectPrivate(ValidateTitle(title), titleOnly: true));

    public SessionChoice ResolveLatest(string? workspace = null, CancellationToken token = default)
    {
        var row = host.Store.BrowsePrivate("", 1, 0, workspace, token).FirstOrDefault();
        return new(row ?? throw new KeyNotFoundException("No active private chat is available here."));
    }

    public IReadOnlyList<SessionChoice> Browse(string query = "", int limit = 10, int offset = 0,
        CancellationToken token = default) =>
        Array.AsReadOnly(host.Store.BrowsePrivate(query, limit, offset, null, token).Select(row => new SessionChoice(row)).ToArray());

    public SessionChoice Resolve(string target, IReadOnlyList<SessionChoice>? choices = null)
    {
        string value = Unwrap(target);
        if (value.Equals("latest", StringComparison.OrdinalIgnoreCase)) return ResolveLatest();
        if (value.Length != 32 && value.All(char.IsAsciiDigit))
        {
            choices ??= Browse();
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                index < 1 || index > choices.Count)
                throw new ArgumentException("Choose a number from the displayed chat list.", nameof(target));
            return choices[index - 1];
        }
        return new(host.Store.SelectPrivate(value));
    }

    private static string Unwrap(string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var text = target.Trim();
        if (text.Length >= 2 && (text[0], text[^1]) is ('<', '>') or ('[', ']') or ('"', '"') or ('\'', '\''))
            text = text[1..^1].Trim();
        if (text.Length == 0 || text.Length > 256 || text.Contains('\0'))
            throw new ArgumentException("Choose a chat by ID, title or number.", nameof(target));
        return text;
    }
}

using System.Security.Cryptography;
using System.Text;
using Hermes.Storage;

namespace Hermes.Application;

/// <summary>A choice shown to the operator. Contains no credentials and never controls where requests are sent.</summary>
public sealed class ChatProviderChoice
{
    internal ChatProviderChoice(SessionInfo session, SessionRoute? previous, SessionRoute current, Preferences settings)
    {
        SessionId = session.Id;
        PriorMessageCount = session.MessageCount;
        PreviousModel = session.Model;
        Previous = previous;
        Current = current;
        NeedsConfirmation = previous == null ? session.MessageCount > 0 : previous != current;
        Endpoint = new Uri(settings.BaseUrl).AbsoluteUri;
        Protocol = settings.Protocol.ToString();
        KeyVariable = settings.KeyVariable;
        SuggestedModel = NeedsConfirmation ? settings.Model : session.Model ?? settings.Model;
    }

    internal SessionRoute? Previous { get; }
    internal int PriorMessageCount { get; }
    internal SessionRoute Current { get; }
    public string SessionId { get; }
    public string? PreviousModel { get; }
    public string? PreviousOrigin => Previous?.Origin;
    public string SuggestedModel { get; }
    public string Endpoint { get; }
    public string Protocol { get; }
    public string KeyVariable { get; }
    public bool NeedsConfirmation { get; }
}

public sealed partial class AgentHost
{
    private static SessionRoute RouteFor(Preferences settings)
    {
        var url = new Uri(settings.BaseUrl);
        // Key material never participates in the binding. Rotating a key in the
        // same configured variable does not invalidate a conversation.
        var route = $"{settings.Protocol}\n{url.AbsoluteUri.TrimEnd('/')}\n{settings.KeyVariable}";
        return new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(route))),
            url.GetLeftPart(UriPartial.Authority));
    }

    public ChatProviderChoice ReviewProvider(string id)
    {
        var (session, previous) = Store.Destination(id);
        var settings = Settings;
        return new(session, previous, RouteFor(settings), settings);
    }

    /// <summary>Pin an explicitly selected model to the destination the operator reviewed.</summary>
    public SessionInfo ChooseChatModel(ChatProviderChoice choice, string model, bool confirmProvider = false)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Any(char.IsControl) || model.Length > 512)
            throw new ArgumentException("Choose a model ID of up to 512 characters.");
        using var lease = Claim(choice.SessionId);
        lock (_settingsLock)
        {
            if (_localChat?.SessionId == choice.SessionId)
                throw new InvalidOperationException("Stop the local model before changing this chat’s provider.");
            if (choice.Current != RouteFor(_settings))
                throw new InvalidOperationException("The selected provider changed. Reopen the model picker.");
            if (choice.NeedsConfirmation && !confirmProvider) throw RouteChanged();
            return Store.ChangeDestination(choice.SessionId, choice.Previous, choice.PreviousModel,
                choice.PriorMessageCount, choice.Current, model.Trim());
        }
    }

    private static InvalidOperationException RouteChanged() => new(
        "The provider for this conversation changed or is unknown. Review the destination in Choose model, " +
        "or run sessions model ID --model MODEL before sending. No conversation data was sent.");

    // Call while holding both the chat's turn lease and the profile settings lock.
    private void CheckDestination(SessionInfo session)
    {
        if (session.ApiManaged) return;
        var (current, previous) = Store.Destination(session.Id);
        var route = RouteFor(_settings);
        if (previous != null)
        {
            if (route != previous) throw RouteChanged();
            return;
        }
        if (current.MessageCount > 0) throw RouteChanged();
        Store.ChangeDestination(session.Id, null, current.Model, 0, route, current.Model ?? _settings.Model);
    }
}

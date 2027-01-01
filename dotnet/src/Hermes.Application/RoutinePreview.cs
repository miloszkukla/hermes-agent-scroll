using System.Globalization;
using Hermes.Context;
using Hermes.Messaging;
using Hermes.Routines;
using Hermes.Runtime;
using Hermes.Tools;

namespace Hermes.Application;

/// <summary>One reviewed definition. The owner and immutable scheduler review never cross the client boundary.</summary>
public sealed class RoutinePreview
{
    internal AgentHost Owner { get; }
    internal Func<string> Commit { get; }
    public string Content { get; }
    public RoutineDraft Draft { get; }
    public IReadOnlyList<DateTimeOffset> NextOccurrences { get; }

    internal RoutinePreview(AgentHost owner, string content, RoutineCreationReview review, Func<string> commit)
    {
        Owner = owner;
        Content = content;
        Draft = review.Draft;
        NextOccurrences = review.NextOccurrences;
        Commit = commit;
    }
}

public sealed partial class AgentHost
{
    private sealed record RoutineRoute(Preferences Settings, Preferences Saved, ProviderOptions Provider,
        string[] Secrets, ReportDestination? Recipient);

    public RoutinePreview PreviewBlueprint(string key, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (BlueprintBlocker(key) is { } reason) throw new InvalidOperationException(reason);
        var inputs = new Dictionary<string, string>(values, StringComparer.Ordinal);
        inputs.TryAdd("deliver", "local");
        var spec = BlueprintCatalog.Fill(key, inputs);
        ReportTarget? target = null;
        if (!string.Equals(spec.Deliver, "local", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(spec.Deliver, "origin", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("A private chat has no messaging origin. Choose local or an exact report alias.");
            var recipient = Reports.Resolve(Profile.Name, spec.Deliver);
            if (recipient.Alias != spec.Deliver || recipient.Profile != Profile.Name)
                throw new InvalidOperationException("Choose the exact report alias from this profile.");
            target = new(recipient.Alias, recipient.Fingerprint);
        }
        var draft = new RoutineDraft(spec.Name, spec.Prompt, spec.RoutineSchedule, TimeZoneInfo.Local.Id,
            CatchUp: false, Delivery: target);
        return PreviewRoutine(Routines.ReviewCreation(draft), null);
    }

    public RoutinePreview PreviewSuggestion(RoutineSuggestion suggestion)
    {
        if (SuggestionBlocker(suggestion) is { } reason) throw new InvalidOperationException(reason);
        return PreviewRoutine(Routines.ReviewSuggestion(suggestion), suggestion);
    }

    public string CommitRoutine(RoutinePreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.Owner != this) throw new InvalidOperationException("Review this routine in the current profile.");
        return preview.Commit();
    }

    private RoutineRoute RoutineDestination(RoutineDraft draft)
    {
        Pause.EnsureRunning();
        lock (_settingsLock)
        {
            if (RoutinePolicy() is { } reason) throw new InvalidOperationException(reason);
            var saved = Profile.Load() with { LastSession = null };
            if (saved != _persisted with { LastSession = null })
                throw new InvalidOperationException("Another process changed this profile. Reopen it before scheduling.");
            var settings = _settings with { LastSession = null };
            if (string.IsNullOrWhiteSpace(settings.Model))
                throw new InvalidOperationException("Choose a model before scheduling this routine.");
            var provider = settings.Provider(_temporaryKey);
            var secrets = KnownSecrets(settings, provider.ApiKey).Union(KnownSecrets(saved, null), StringComparer.Ordinal).ToArray();
            _apiPin?.CheckSecrets(secrets);
            _ = ClientFor(provider);
            var destination = draft.Delivery == null ? null : ResolveReport(draft.Delivery);
            if (destination != null && (destination.Profile != Profile.Name ||
                destination.Alias != draft.Delivery!.Alias || destination.Fingerprint != draft.Delivery.Fingerprint))
                throw new InvalidOperationException("The report destination changed. Review it again.");
            return new(settings, saved, provider, secrets, destination);
        }
    }

    private RoutinePreview PreviewRoutine(RoutineCreationReview review, RoutineSuggestion? suggestion)
    {
        var route = RoutineDestination(review.Draft);
        string content = RoutineDescription(review, route);
        if (SecretRedactor.Redact(content, route.Secrets) != content ||
            content.Any(c => c != '\n' && FileAccessPolicy.UnsafeControl(c)))
            throw new InvalidOperationException("Remove credentials and hidden characters before reviewing this routine.");

        return new(this, content, review, () =>
        {
            lock (_settingsLock)
            {
                if (suggestion != null && SuggestionBlocker(suggestion) is { } reason)
                    throw new InvalidOperationException(reason);
                var actual = RoutineDestination(review.Draft);
                if (route.Settings != actual.Settings || route.Saved != actual.Saved || route.Provider != actual.Provider ||
                    route.Recipient != actual.Recipient || !route.Secrets.SequenceEqual(actual.Secrets))
                    throw new InvalidOperationException("The profile, provider or delivery changed. Review the routine again.");
                return Routines.CommitCreation(review);
            }
        });
    }

    private string RoutineDescription(RoutineCreationReview review, RoutineRoute route)
    {
        var draft = review.Draft;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(review.TimeZone);
        string dates = string.Join("\n", review.NextOccurrences.Select(when =>
            TimeZoneInfo.ConvertTime(when, zone).ToString("ddd, dd MMM yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture)));
        string delivery = route.Recipient is { } recipient ?
            $"Send each report to {recipient.Alias} via {recipient.Platform} at {recipient.Address}. " +
            "Replies marked [SILENT] stay local. External reports exclude private profile context." :
            "Local routine inbox only. No outgoing message. The model can receive private profile context.";
        string repeat = draft.Repeat is int count ? $"Up to {count} run(s)" : "Repeats until paused or deleted";
        string missed = draft.CatchUp ?? route.Settings.CatchUpMissed ? "Catch up missed runs" : "Skip missed runs";
        string saved = SameEndpoint(route.Settings, route.Saved) && route.Settings.Model == route.Saved.Model ? "" :
            $"\nSaved profile   {route.Saved.Model}   {route.Saved.BaseUrl}   {route.Saved.Protocol}";
        string access = route.Settings.Access == AccessMode.Chat || route.Recipient != null && draft.Workspace == null ?
            "Chat only" : "Read-only tools allowed by this profile";

        return $"{draft.Name}   ·   Profile {Profile.Name}\nSchedule   {draft.Schedule}   ({review.TimeZone})\n" +
            $"{repeat}. {missed}.\n\n{delivery}\n\n" +
            $"Current model   {route.Provider.Model}   ·   {route.Provider.Kind}\nEndpoint   {route.Provider.BaseUrl}{saved}\n" +
            $"Workspace   {draft.Workspace ?? "None"}\nAccess   {access}\n\nNext runs\n{dates}\n\n" +
            "Each future run starts a chat using the profile settings and credentials\n" +
            "at that time. Provider charges may apply. No immediate run.\n\nPrompt   " + draft.Prompt;
    }
}

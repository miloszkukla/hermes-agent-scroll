using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    // Never call Provider() or select a fallback for a mixture. Only the variable on each
    // approved endpoint can supply its credential. The normal route is solely a chat binding.
    private sealed record MixturePlan(MixturePreset Preset, Preferences Settings, Preferences Persisted,
        ProviderOptions[] Options, string[] Secrets, MixtureSnapshot Snapshot)
    {
        internal int AdvisorCount => Options.Length - 1;
        public override string ToString() => "Private mixture";
    }

    private static InvalidOperationException MixtureChanged() => new(
        "The chat, profile, credentials, cost or provider changed. Review a new mixture request.");

    private MixturePlan PrepareMixture(string? sessionId, string? workspace, string? model,
        string prompt, MixturePreset preset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Pause.EnsureRunning();
        if (sessionId != null && ChatInUse(sessionId))
            throw new InvalidOperationException("Wait for this chat to become idle before starting a mixture.");
        lock (_settingsLock)
        {
            var (options, secrets) = MixtureRoutes(preset);
            MixtureBatch.ValidatePrompt(prompt, secrets);
            if (sessionId == null) model ??= _settings.Model;
            var destinations = preset.Routes().Select(r => new MixtureDestination(RouteFor(new Preferences
            {
                BaseUrl = r.BaseUrl, Protocol = r.Protocol, KeyVariable = r.KeyVariable
            }), r.Model)).ToArray();
            var snapshot = Store.ReadMixture(sessionId, workspace, model, RouteFor(_settings), prompt, destinations, token);
            string? ordinary = snapshot.Session?.Model ?? model ?? _settings.Model;
            if (string.IsNullOrWhiteSpace(ordinary) || ordinary.Length > 512 || ordinary.Any(char.IsControl) ||
                WorkspaceReferences.HasHiddenControls(ordinary) || SecretRedactor.Redact(ordinary, secrets) != ordinary)
                throw new ArgumentException("Choose a valid ordinary chat model before starting a mixture.");
            return new(preset, _settings, _persisted, options, secrets, snapshot);
        }
    }

    // Called with _settingsLock held. Settings changes, including changes by another client,
    // invalidate this operation. Simply selecting a tab does not repoint the conversation.
    private (ProviderOptions[] Options, string[] Secrets) MixtureRoutes(MixturePreset preset)
    {
        if (_apiPin != null || _localChat != null)
            throw new InvalidOperationException("Use an ordinary private chat for a mixture request.");
        Mixtures.EnsureCurrent(preset);
        if (Profile.Load() with { LastSession = _persisted.LastSession } != _persisted) throw MixtureChanged();
        int output = Math.Min(2048, _settings.OutputTokens);
        var selected = new Dictionary<string, string>(StringComparer.Ordinal);
        var options = new List<ProviderOptions>();
        foreach (var route in preset.Routes())
        {
            var key = Resolve(route.KeyVariable);
            if (route.KeyVariable.Length > 0 && (string.IsNullOrWhiteSpace(key) || key.Length > 8192 ||
                key.Any(c => c is < '!' or > '~')))
                throw new InvalidOperationException("Set each configured mixture key variable before starting a request.");
            if (key != null)
            {
                string address = FallbackEndpoint.Normalize(route.BaseUrl);
                if (selected.TryGetValue(key, out var previous) && previous != address) throw Reused();
                selected[key] = address;
            }
            options.Add(new(route.Protocol, route.BaseUrl, route.Model, key, output) { AllowRequestRetries = false });
        }
        Check(_settings);
        Check(_persisted);
        CheckKey(_settings.BaseUrl, _temporaryKey);
        var secrets = BundleMasks(KnownSecrets(_settings, _temporaryKey)
            .Concat(KnownSecrets(_persisted, null)).Concat(selected.Keys));
        return (options.ToArray(), secrets);

        static string? Resolve(string? name) =>
            string.IsNullOrEmpty(name) ? null : Environment.GetEnvironmentVariable(name);

        static InvalidOperationException Reused() => new(
            "Use separate credentials for different provider URLs before starting a mixture.");

        void CheckKey(string address, string? key)
        {
            if (key != null && selected.TryGetValue(key, out var expected) && expected != FallbackEndpoint.Normalize(address))
                throw Reused();
        }

        void Check(Preferences settings)
        {
            CheckKey(settings.BaseUrl, Resolve(settings.KeyVariable));
            foreach (var route in settings.Fallbacks?.Routes() ?? []) CheckKey(route.BaseUrl, Resolve(route.KeyVariable));
            if (settings.Subagents is { } workers) CheckKey(workers.BaseUrl, Resolve(workers.KeyVariable));
            if (settings.Images is { } images) CheckKey(images.BaseUrl, Resolve(images.KeyVariable));
            if (settings.Speech is { } speech) CheckKey(speech.BaseUrl, Resolve(speech.KeyVariable));
            if (settings.Transcription is { } transcribe) CheckKey(transcribe.BaseUrl, Resolve(transcribe.KeyVariable));
        }
    }

    private ApprovalRequest ReviewMixture(MixturePlan plan, MixtureBatch batch, MixtureLease? lease,
        CancellationToken token, bool publishing = false)
    {
        token.ThrowIfCancellationRequested();
        // A pause blocks new dispatches. A previously dispatched final answer can still commit.
        if (!publishing) Pause.EnsureRunning();
        lock (_settingsLock)
        {
            var (options, secrets) = MixtureRoutes(plan.Preset);
            if (_settings with { LastSession = plan.Settings.LastSession } != plan.Settings ||
                _persisted with { LastSession = plan.Persisted.LastSession } != plan.Persisted ||
                !options.SequenceEqual(plan.Options) || !secrets.SequenceEqual(plan.Secrets)) throw MixtureChanged();
            if (lease != null) Store.CheckMixture(lease);
            var review = batch.Review(Profile, plan.Preset, plan.Options);
            if (WorkspaceReferences.HasHiddenControls(review.Details) ||
                SecretRedactor.Redact(review.Details, plan.Secrets) != review.Details)
                throw new InvalidDataException("Unable to safely display this request. Check the prompt and provider settings.");
            token.ThrowIfCancellationRequested();
            return review;
        }
    }
}

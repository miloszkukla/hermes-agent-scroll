using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private int _runningAutomations;
    private const string DispatchHold = "New work was paused. Review this run before resuming.";
    private const string InterruptedLoop = "Interrupted. Inspect the last check for unfinished actions before resuming.";

    private sealed record AutomationRoute(Preferences Settings, ProviderOptions Provider, string[] Secrets,
        string? Workspace, string? SessionModel, string Personality);

    private AutomationRoute AutomationDestination(SessionInfo session, string? personality)
    {
        if (session.ApiManaged || session.Archived)
            throw new InvalidOperationException("Automatic runs require an active private chat.");
        lock (_settingsLock)
        {
            CheckDestination(session);
            if (Profile.Load() with { LastSession = _persisted.LastSession } != _persisted)
                throw new InvalidOperationException("Another process changed this profile. Reopen it before running this chat.");
            string model = string.IsNullOrWhiteSpace(session.Model) ? _settings.Model : session.Model;
            if (string.IsNullOrWhiteSpace(model)) throw new InvalidOperationException("Choose a model before starting this chat.");
            var options = _settings.Provider(_temporaryKey, model);
            var secrets = KnownSecrets(_settings, options.ApiKey);
            _apiPin?.CheckSecrets(secrets);
            _ = ClientFor(options);
            return new(_settings, options, secrets, session.Workspace, session.Model, Personalities.Normalize(personality));
        }
    }

    private void CheckAutomationDestination(string id, AutomationRoute route)
    {
        var session = Store.Get(id) ?? throw new InvalidOperationException("The chat was removed.");
        var actual = AutomationDestination(session, route.Personality);
        if (actual.Settings with { LastSession = route.Settings.LastSession } != route.Settings ||
            actual.Provider != route.Provider || actual.Workspace != route.Workspace || actual.SessionModel != route.SessionModel ||
            !actual.Secrets.SequenceEqual(route.Secrets))
            throw new InvalidOperationException("The chat, provider or access settings changed. Review the run again.");
    }

    private static string DescribeRoute(AutomationRoute route) =>
        $"Model   {route.Provider.Model}\nEndpoint   {route.Provider.BaseUrl}\n" +
        $"Protocol   {route.Provider.Kind}\nProject   {route.Workspace ?? "None"}\n" +
        $"Tools   {route.Settings.Access}\nPersonality   {route.Personality}\n\n";

    // Called with the chat lease held, after the operator has seen the destination and terms.
    private void AdmitAutomation(SessionInfo session, AutomationRoute route, CancellationToken token)
    {
        string id = session.Id;
        token.ThrowIfCancellationRequested();
        Pause.EnsureRunning();
        lock (_settingsLock)
        {
            CheckAutomationDestination(id, route);
            if (Store.Get(id)?.MessageCount != session.MessageCount)
                throw new InvalidOperationException("The conversation changed while awaiting approval. Review it again.");
            _runningAutomations++;
        }
    }

    private sealed class AutomaticTurn(Func<bool> active)
    {
        internal bool Declined { get; private set; }

        internal TurnCallbacks Callbacks(TurnCallbacks callbacks, string personality) => callbacks with
        {
            OfferFallbacks = false, Personality = personality,
            Approve = async (request, cancellation) =>
            {
                if (Declined || !active()) return false;
                bool accepted = await callbacks.Approve!(request, cancellation).ConfigureAwait(false);
                if (accepted && !active()) accepted = false;
                if (!accepted) Declined = true;
                return accepted;
            },
            Ask = callbacks.Ask == null ? null : async (question, cancellation) =>
            {
                if (Declined || !active()) return null;
                var response = await callbacks.Ask(question, cancellation).ConfigureAwait(false);
                if (!active()) return null;
                if (string.IsNullOrWhiteSpace(response)) Declined = true;
                return response;
            }
        };
    }

    private Task<GoalJudgment> CheckReportAsync(string id, string objective, IReadOnlyList<string> criteria,
        ChatMessage reply, AutomationRoute route,
        Action<TokenUsage>? usage, CancellationToken token, GoalContract? contract = null)
    {
        var options = route.Provider with { MaxOutputTokens = Math.Min(4096, route.Provider.MaxOutputTokens), AllowRequestRetries = false };
        var client = ClientFor(options);
        var provider = client == _client ? _createProvider(options) : new HttpChatProvider(client, options);
        return GoalJudge.EvaluateAsync(provider, objective, criteria, reply, charge =>
        {
            Store.AddUsage(id, charge.InputTokens, charge.OutputTokens, options.Model, charge.CachedTokens);
            usage?.Invoke(charge);
        }, route.Secrets, route.Settings.ContextWindow - options.MaxOutputTokens, token: token, contract: contract);
    }

    private async Task WatchAutomationAsync(Func<bool> active, CancellationTokenSource stop)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(350));
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
                if (!active())
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                    return;
                }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await stop.CancelAsync().ConfigureAwait(false);
        }
    }
}

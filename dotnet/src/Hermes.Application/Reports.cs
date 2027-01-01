using Hermes.Context;
using Hermes.Messaging;
using Hermes.Routines;

namespace Hermes.Application;

/// <summary>Operator-owned routing. A model never sees channel credentials or chooses the recipient.</summary>
public interface IReportChannels
{
    IReadOnlyList<ReportDestination> Destinations(string profile);
    ReportDestination Resolve(string profile, string alias, string? expectedFingerprint = null);
    Task<ReportDeliveryResult> SendAsync(string profile, ReportTarget target, string text, CancellationToken token);
}

internal sealed class ReportChannels : IReportChannels
{
    public IReadOnlyList<ReportDestination> Destinations(string profile) => ReportDelivery.Destinations(profile);
    public ReportDestination Resolve(string profile, string alias, string? expectedFingerprint = null) =>
        ReportDelivery.Resolve(profile, alias, expectedFingerprint);
    public Task<ReportDeliveryResult> SendAsync(string profile, ReportTarget target, string text, CancellationToken token) =>
        ReportDelivery.SendAsync(profile, target.Alias, target.Fingerprint, text, token);
}

public sealed partial class AgentHost
{
    public ReportDestination ResolveReport(ReportTarget target) =>
        Reports.Resolve(Profile.Name, target.Alias, target.Fingerprint);

    private async Task<string> RunReportAsync(Routine routine, RoutineExecution execution, ReportTarget target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var destination = ResolveReport(target);
        var route = Settings;
        var secrets = ProviderSecrets(route);
        var mode = routine.Workspace != null && route.Access != AccessMode.Chat && route.Allows(Toolset.Files)
            ? AccessMode.ReadOnly : AccessMode.Chat;
        var prompt = routine.Prompt + "\n\nReturn the report for the configured recipient. " +
            "If there is nothing new to report, reply with exactly [SILENT] to suppress delivery.";
        var chat = CreateChat(TitleFrom(routine.Name), routine.Workspace, route.Model);
        try
        {
            execution.LinkSession(chat.Id);
            var answer = await SendAdmittedAsync(chat.Id, prompt, cancellationToken: token, unattended: true, accessOverride: mode,
                workspaceOnly: true, expectedWorkspace: routine.Workspace, expectedSettings: route).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (answer.IsError) throw new InvalidOperationException("The agent could not prepare the report.");
            var text = SecretRedactor.Redact(answer.Content.Trim(), secrets);
            if (text.Length == 0) throw new InvalidOperationException("The agent produced an empty report.");
            if (ReportFilter.Silent(text)) return "[SILENT]";
            var sent = await Reports.SendAsync(Profile.Name, target, text, token).ConfigureAwait(false);
            if (sent.Ambiguous)
                throw new InvalidOperationException($"Delivery to {target.Alias} is unconfirmed. Check the recipient and chat {chat.Id} before retrying.");
            if (!sent.Sent)
                throw new InvalidOperationException($"Report to {target.Alias} could not be delivered. The answer is saved in chat {chat.Id}.");
            return $"Delivered to {destination.Alias} ({destination.Platform})\n\n{text}";
        }
        finally { ForgetTools(chat.Id); }
    }
}

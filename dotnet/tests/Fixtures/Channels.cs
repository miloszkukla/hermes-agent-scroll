using Hermes.Application;
using Hermes.Messaging;
using Hermes.Routines;

namespace Hermes.Fixtures;

internal sealed class Channels : IReportChannels
{
    public ReportTarget Recipient { get; set; } = new("briefing", new string('a', 64));
    public List<string> Sent { get; } = [];
    public bool Ambiguous { get; set; }
    public IReadOnlyList<ReportDestination> Destinations(string profile) => [Resolve(profile, Recipient.Alias)];

    public ReportDestination Resolve(string profile, string alias, string? expectedFingerprint = null)
    {
        if (profile != "default" || alias != Recipient.Alias || expectedFingerprint != null && expectedFingerprint != Recipient.Fingerprint)
            throw new InvalidOperationException("Destination changed.");
        return new(profile, alias, "matrix", "team", Recipient.Fingerprint);
    }

    public Task<ReportDeliveryResult> SendAsync(string profile, ReportTarget recipient, string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Resolve(profile, recipient.Alias, recipient.Fingerprint);
        Sent.Add(text);
        return Task.FromResult(new ReportDeliveryResult(!Ambiguous, Ambiguous, null));
    }
}

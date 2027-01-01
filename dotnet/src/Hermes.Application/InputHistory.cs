using System.Globalization;
using System.Text;
using Hermes.Context;
using Hermes.Storage;

namespace Hermes.Application;

// Durable source identity only. An inactive editor must not retain a draft or send authorization.
internal sealed record InputEditKey(AgentHost Owner, string SessionId, DateTimeOffset Created, string? Workspace,
    string? Model, string? Destination, string? Origin, long Sequence, string Original);

/// <summary>A text-only candidate. It carries no attachments, tool state or dispatch authority.</summary>
internal sealed class RecalledInput(AgentHost owner, InputSource source)
{
    internal AgentHost Owner => owner;
    internal InputSource Source => source;
    internal string SessionId => source.Boundary.SessionId;
    internal long Sequence => source.Sequence;
    internal string Text => source.Original;
    internal InputEditKey EditKey
    {
        get
        {
            var origin = source.Boundary;
            return new(owner, SessionId, origin.CreatedAt, origin.Workspace, origin.Model,
                origin.Route?.Id, origin.Route?.Origin, Sequence, Text);
        }
    }
    internal bool SameChat(RecalledInput other) => owner == other.Owner &&
        source.Boundary with { LastSequence = other.Source.Boundary.LastSequence } == other.Source.Boundary;
}

public sealed partial class AgentHost
{
    internal RecalledInput? RecallInput(string id, long cursor, bool newer, string draft)
    {
        var (boundary, inputs) = Store.InputHistory(id, cursor, newer);
        foreach (var (sequence, text) in inputs)
            if (IsRecallText(text)) return new(this, new(boundary, sequence, text, draft));
        return null;
    }

    private bool IsRecallText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.AsSpan().TrimStart().StartsWith('/') ||
            Encoding.UTF8.GetByteCount(text) > 16384 || !CompactionRecovery.Genuine(text) ||
            text.Contains("--- Attached Context ---", StringComparison.Ordinal) || LiveReplyShare.ContainsInvitation(text))
            return false;
        foreach (var rune in text.EnumerateRunes())
            if (rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format ||
                Rune.IsControl(rune) && rune.Value is not ('\n' or '\r' or '\t')) return false;
        return RedactCredentials(text) == text;
    }

    internal void CheckRecall(string id, string text, RecalledInput recall)
    {
        if (recall.Owner != this || recall.SessionId != id || recall.Source.Boundary != Store.ReadLiveBoundary(id))
            throw new InvalidOperationException("The private chat changed. Return to your draft and recall the message again.");
        if (!IsRecallText(text) || text != recall.Text && !IsRecallText(recall.Text))
            throw new InvalidOperationException("History sends plain text only. Return to your draft for commands or sensitive input.");
    }
}

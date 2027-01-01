using Hermes.Context;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Learning;

/// <summary>Bind the anonymous update target to one guide actually loaded during the latest user turn.</summary>
internal sealed class SkillEvidence(SkillCatalog catalog, IReadOnlyList<string> secrets)
{
    internal const string Reference = "guide-1";
    private readonly Dictionary<string, SkillLessonSource?> _sources = new(StringComparer.Ordinal);
    private SkillLessonSource? _observed;
    private bool _ambiguous;

    internal SkillLessonSource? Eligible => _ambiguous || _observed?.Info.IsBundled != false ? null : _observed;

    private SkillLessonSource? Lookup(string name)
    {
        if (_sources.TryGetValue(name, out var cached)) return cached;
        if (_sources.Count >= 8 || name.Length is 0 or > 129) return null;
        try
        {
            return _sources[name] = catalog.ReadForLesson(name);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidDataException or
            InvalidOperationException or UnauthorizedAccessException or NotSupportedException)
        {
            return _sources[name] = null;
        }
    }

    private void Observe(SkillLessonSource? source)
    {
        if (source == null || _observed != null && _observed.Info.Path != source.Info.Path ||
            SecretRedactor.Redact(source.Text, secrets) != source.Text)
            _ambiguous = true;
        else
            _observed = source;
    }

    internal void InspectViews(IReadOnlyList<ChatMessage> history, int userIndex, CancellationToken token)
    {
        if (history.Count - userIndex > ReviewSignals.ShortChat)
        {
            _ambiguous = true;
            return;
        }
        for (var index = userIndex + 1; index < history.Count && !_ambiguous; index++)
        {
            token.ThrowIfCancellationRequested();
            if (history[index] is not { Role: "assistant", IsError: false, ToolCalls: { } calls }) continue;
            if (calls.Count > 64) { _ambiguous = true; return; }
            foreach (var call in calls)
            {
                if (SkillViewEvidence.Read(history, index, call) is not { } view) continue;
                var source = Lookup(view.Requested);
                Observe(source != null && (view.Timestamp == null || source.LastWriteUtc <= view.Timestamp.Value.UtcDateTime) &&
                    view.Name == source.Info.Name && view.Content == source.Text ? source : null);
            }
        }
    }

    // Desktop shortcuts, terminal shortcuts and --skills prepend guides to user text.
    // Strip only exact matches. Omit a stale or unverifiable activation instead of guessing where its body ends.
    internal string Question(ChatMessage row, bool record)
    {
        var rest = AttachedContext.Original(row.Content);
        if (rest.Length > 1_500_000) return "";
        for (var index = 0; index <= 5; index++)
        {
            string? name;
            const string selected = "[Selected skill ";
            const string use = "Use the ";
            if (rest.StartsWith(selected, StringComparison.Ordinal))
            {
                var end = rest.IndexOf("]\n", StringComparison.Ordinal);
                if (end < selected.Length || end > 160) return "";
                name = rest[selected.Length..end];
                rest = rest[(end + 2)..];
            }
            else if (rest.StartsWith(use, StringComparison.Ordinal))
            {
                var split = rest.IndexOf(" skill.\n\n---", StringComparison.Ordinal);
                if (split < 0) return rest;
                if (split <= use.Length || split > use.Length + 129) return "";
                name = rest[use.Length..split];
                rest = rest[(split + " skill.\n\n".Length)..];
            }
            else if (rest.StartsWith("---", StringComparison.Ordinal) && rest.Length >= 4 &&
                rest[3] is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029')
            {
                var header = rest[..Math.Min(rest.Length, 32_780)].ReplaceLineEndings("\n");
                var end = header.IndexOf("\n---\n", StringComparison.Ordinal);
                if (end < 4) return "";
                try
                {
                    var fields = SkillCatalog.ParseHeader(header[4..end]).Children;
                    if (!fields.TryGetValue("name", out var value) || !fields.ContainsKey("description")) return rest;
                    name = value.ToString();
                }
                catch (ArgumentException) { return ""; }
            }
            else return rest;

            if (index == 5 || Lookup(name) is not { } source || source.LastWriteUtc > row.Timestamp?.UtcDateTime ||
                !rest.StartsWith(source.Text, StringComparison.Ordinal))
                return "";
            rest = rest[source.Text.Length..];
            if (rest.Length > 0 && !rest.StartsWith("\n\n", StringComparison.Ordinal)) return "";
            if (record) Observe(source);
            if (rest.Length == 0) return "";
            rest = rest[2..];
        }
        return "";
    }
}

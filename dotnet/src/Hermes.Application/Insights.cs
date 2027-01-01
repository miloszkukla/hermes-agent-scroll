using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application;

/// <summary>Profile-wide UTC activity. Recorded messages and metered requests have independent date coverage.</summary>
public sealed record InsightReport(
    int Days, string Source, DateOnly From, DateOnly Through,
    TokenUsage Totals, long Requests, int MeteredSessions, IReadOnlyList<ModelUsage> Models,
    IReadOnlyList<DailyUsage> Daily, ActivityReport Activity,
    int ActiveDays, int CurrentStreak, int LongestStreak, int? PeakHour,
    IReadOnlyList<long> Weekdays, IReadOnlyList<string> Observations)
{
    public bool Empty => Activity.Messages == 0 && Requests == 0;
}

public sealed partial class AgentHost
{
    /// <summary>
    /// Summarize the selected profile without loading chat bodies. The native clients share one source.
    /// An isolated messaging route can request counts without tool, skill or model names.
    /// </summary>
    public InsightReport Insights(int days = 30, string? source = null, CancellationToken token = default,
        bool countsOnly = false)
    {
        if (days is < 1 or > 3650)
            throw new ArgumentOutOfRangeException(nameof(days), "Choose a reporting period of 1–3650 days.");
        if (source?.Trim().ToLowerInvariant() is not (null or "native" or "all"))
            throw new ArgumentException("Use --source native for this profile. Native clients share one history and messaging routes are isolated.");
        token.ThrowIfCancellationRequested();
        DateOnly through = DateOnly.FromDateTime(DateTime.UtcNow);
        DateOnly from = through.AddDays(1 - days);
        var usage = Store.Usage(from, through, countsOnly: countsOnly);
        var activity = Store.Activity(from, through, token, countsOnly: countsOnly);
        token.ThrowIfCancellationRequested();

        IReadOnlyList<ModelUsage> models = [];
        if (!countsOnly)
        {
            string[] secrets;
            lock (_settingsLock) secrets = KnownSecrets(_settings, _temporaryKey);
            string Label(string text)
            {
                string safe = SecretRedactor.Redact(text, secrets);
                if (safe.Length > 160 || safe.Any(char.IsControl)) return "(hidden)";
                return safe;
            }
            ActivityCount[] Labels(IReadOnlyList<ActivityCount> counts) =>
                counts.GroupBy(x => Label(x.Name), StringComparer.Ordinal)
                    .Select(g => new ActivityCount(g.Key, g.Sum(x => x.Count)))
                    .OrderByDescending(x => x.Count).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
            activity = activity with { Tools = Labels(activity.Tools), Skills = Labels(activity.Skills) };
            models = usage.Models.GroupBy(m => m.Model == null ? null : Label(m.Model), StringComparer.Ordinal)
                .Select(g => new ModelUsage(g.Key, new TokenUsage(g.Sum(m => m.Totals.InputTokens),
                    g.Sum(m => m.Totals.OutputTokens), g.Sum(m => m.Totals.CachedTokens)), g.Sum(m => m.Requests)))
                .OrderByDescending(m => (decimal)m.Totals.InputTokens + m.Totals.OutputTokens)
                .ThenBy(m => m.Model, StringComparer.Ordinal).ToArray();
        }

        long[] weekdays = new long[7];
        int streak = 0, longest = 0;
        DateOnly? previous = null;
        foreach (var day in activity.Daily.OrderBy(d => d.Day))
        {
            weekdays[((int)day.Day.DayOfWeek + 6) % 7] += day.Count;
            streak = previous?.DayNumber == day.Day.DayNumber - 1 ? streak + 1 : 1;
            longest = Math.Max(longest, streak);
            previous = day.Day;
        }
        int? peakHour = activity.Messages == 0 ? null : Enumerable.Range(0, 24).MaxBy(h => activity.Hours[h]);
        var observations = new List<string>();
        if (!countsOnly && activity.Daily.Count > 0 && activity.Daily.MaxBy(d => d.Count) is { } peak)
        {
            observations.Add($"Busiest day  {peak.Day:yyyy-MM-dd} UTC with {peak.Count:N0} {(peak.Count == 1 ? "message" : "messages")}");
            observations.Add($"Messages per active day  {(double)activity.Messages / activity.Daily.Count:N1}");
        }

        return new(days, "native", from, through, usage.Totals, usage.Requests, usage.SessionCount, models,
            usage.Daily, activity, activity.Daily.Count, previous == through ? streak : 0, longest,
            peakHour, weekdays, observations);
    }
}

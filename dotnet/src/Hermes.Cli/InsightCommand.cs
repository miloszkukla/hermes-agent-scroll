using System.Globalization;
using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private int InsightsCommand(Arguments options, CancellationToken token, bool chat = false)
    {
        foreach (string key in options.Keys)
            if (key is not ("days" or "source" or "limit") &&
                (chat || key is not ("home" or "profile" or "quiet" or "json" or "format")))
                throw new ArgumentException($"Unsupported insights option --{key}.");
        if (options.Get("format") is not (null or "text" or "json"))
            throw new ArgumentException("Choose text or JSON output for insights.");
        int days = options.Number("days") ?? 30;
        if (options.At(1) is { } raw && (options.At(2) != null || options.Has("days") ||
            !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out days)))
            throw new ArgumentException("Use insights N or insights --days N to choose one period.");
        int limit = options.Number("limit") ?? 10;
        if (limit is < 1 or > 200)
            throw new ArgumentException("Use --limit with a value between 1 and 200.");
        var report = _host.Insights(days, options.Get("source"), token);
        return Print(report, _args.Json ? "" : RenderInsights(report, limit));
    }

    private static string RenderInsights(InsightReport report, int limit)
    {
        string heading = $"Hermes insights    {report.From:yyyy-MM-dd} to {report.Through:yyyy-MM-dd} UTC";
        if (report.Empty)
            return heading + "\nNo saved activity or dated provider usage in this period.";

        var activity = report.Activity;
        var totals = report.Totals;
        var lines = new List<string>
        {
            heading,
            $"{activity.Messages:N0} messages in {activity.Sessions:N0} chats    " +
                $"{activity.UserMessages:N0} user    {activity.AssistantMessages:N0} assistant",
            $"{activity.ToolCalls:N0} tool calls    {activity.ToolErrors:N0} tool errors",
            $"{report.Requests:N0} requests in {report.MeteredSessions:N0} metered chats",
            $"Tokens    {totals.InputTokens:N0} in    {totals.OutputTokens:N0} out    {totals.CachedTokens:N0} cached"
        };

        if (report.ActiveDays > 0)
        {
            lines.Add($"\n{report.ActiveDays:N0} active days    {report.CurrentStreak:N0} day current streak    " +
                $"{report.LongestStreak:N0} day longest streak");
            if (report.PeakHour is { } hour) lines.Add($"Busiest hour  {hour:D2}:00 UTC");
            lines.AddRange(report.Observations);
            lines.Add("\nMessages by weekday");
            string[] labels = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
            long max = report.Weekdays.Max();
            for (int i = 0; i < labels.Length; i++)
            {
                long n = report.Weekdays[i];
                lines.Add($"{labels[i]}  {Bar(n, max),-20}  {n:N0}");
            }
        }

        if (report.Models.Count != 0)
        {
            lines.Add("\nModel requests and tokens");
            lines.AddRange(report.Models.Take(limit).Select(m =>
                $"{m.Model ?? "(unknown)"}  {m.Requests:N0} requests    {m.Totals.InputTokens:N0} in    " +
                $"{m.Totals.OutputTokens:N0} out    {m.Totals.CachedTokens:N0} cached"));
        }
        Ranked("Tool calls", activity.Tools);
        Ranked("Skill views", activity.Skills);

        var messages = activity.Daily.ToDictionary(d => d.Day, d => d.Count);
        var usage = report.Daily.ToDictionary(d => d.Day);
        lines.Add("\nRecent activity");
        foreach (var day in messages.Keys.Union(usage.Keys).OrderDescending().Take(limit))
        {
            var row = usage.GetValueOrDefault(day);
            lines.Add($"{day:yyyy-MM-dd}  {messages.GetValueOrDefault(day),5:N0} messages    " +
                $"{row?.Requests ?? 0:N0} requests    {row?.Totals.InputTokens ?? 0:N0} in    {row?.Totals.OutputTokens ?? 0:N0} out");
        }
        return string.Join('\n', lines);

        static string Bar(long value, long peak) => value == 0 ? "" : new string('■', Math.Max(1, (int)Math.Round(value * 20d / peak)));
        void Ranked(string title, IReadOnlyList<ActivityCount> counts)
        {
            if (counts.Count == 0) return;
            lines.Add("\n" + title);
            long peak = counts.Max(item => item.Count);
            lines.AddRange(counts.Take(limit).Select(item => $"{Bar(item.Count, peak),-20}  {item.Count,6:N0}  {item.Name}"));
        }
    }
}

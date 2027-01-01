using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Cronos;

namespace Hermes.Routines;

/// <summary>Hermes durations, one-shot instants, natural weekday phrases and cron expressions.</summary>
public sealed partial class RoutineSchedule
{
    internal const int MaxCountedSlots = 1000;

    private static readonly Dictionary<string, string> Weekdays = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sunday"] = "0", ["sun"] = "0",
        ["monday"] = "1", ["mon"] = "1",
        ["tuesday"] = "2", ["tue"] = "2", ["tues"] = "2",
        ["wednesday"] = "3", ["wed"] = "3", ["weds"] = "3",
        ["thursday"] = "4", ["thu"] = "4", ["thur"] = "4", ["thurs"] = "4",
        ["friday"] = "5", ["fri"] = "5",
        ["saturday"] = "6", ["sat"] = "6"
    };

    private readonly TimeZoneInfo _zone;
    private readonly CronExpression[] _expressions;
    private readonly bool _repeatHour;
    private readonly TimeSpan _delay;
    private readonly DateTimeOffset? _instant;

    private RoutineSchedule(TimeZoneInfo zone, bool once = false, TimeSpan delay = default,
        DateTimeOffset? instant = null, CronExpression[]? expressions = null, bool repeatHour = false)
    {
        _zone = zone;
        _delay = delay;
        _instant = instant;
        _expressions = expressions ?? [];
        _repeatHour = repeatHour;
        Once = once;
    }

    internal bool Once { get; }
    internal bool IsCron => _expressions.Length != 0;

    public static DateTimeOffset Next(string schedule, DateTimeOffset after, string? timeZone = null) =>
        Parse(schedule, timeZone, TimeZoneInfo.Local).Next(after);

    /// <summary>Normalize Hermes repeat aliases. A null result means no run limit.</summary>
    public static int? ParseRepeat(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "forever" or "infinite" or "inf" or "none" => null,
        "once" or "one" or "1x" => 1,
        var text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) =>
            count > 0 ? count : null,
        _ => throw new ArgumentException("Repeat must be a whole number, 'once' or 'forever'.", nameof(value))
    };

    internal static RoutineSchedule Parse(string schedule, string? timeZone, TimeZoneInfo defaultZone)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schedule);
        var zone = ResolveZone(timeZone, defaultZone);
        var text = schedule.Trim().ToLowerInvariant();
        if (text.Length > 512)
            throw new ArgumentException("Schedule is too long.", nameof(schedule));

        var duration = Duration().Match(text);
        if (duration.Success)
        {
            var count = duration.Groups[2].Value;
            if (count.Length == 0)
                count = "1";
            if (!int.TryParse(count, CultureInfo.InvariantCulture, out var units) || units < 1)
                throw new ArgumentException("Use a positive whole number of minutes, hours or days.", nameof(schedule));

            var minutes = units * (duration.Groups[3].Value[0] switch { 'm' => 1L, 'h' => 60L, _ => 1440L });
            if (minutes > int.MaxValue)
                throw new ArgumentException("Duration is too long.", nameof(schedule));
            return new(zone, once: duration.Groups[1].Value == "in", delay: TimeSpan.FromMinutes(minutes));
        }

        if (IsoTimestamp().IsMatch(text))
        {
            var value = text.ToUpperInvariant();
            if (value.EndsWith('Z') || value.Length > 10 && value[10..].IndexOfAny(['+', '-']) >= 0)
            {
                if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
                    return new(zone, once: true, instant: instant.ToUniversalTime());
            }
            else if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall))
            {
                // A fixed wall time refers to its first occurrence on an autumn clock change.
                var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
                return new(zone, once: true, instant: new DateTimeOffset(wall, offset).ToUniversalTime());
            }
            throw new ArgumentException("Invalid ISO date or time.", nameof(schedule));
        }

        var cron = NaturalCron(text) ?? text switch
        {
            "@hourly" => "0 * * * *",
            "@daily" or "@midnight" => "0 0 * * *",
            "@weekly" => "0 0 * * 0",
            "@monthly" => "0 0 1 * *",
            "@annually" or "@yearly" => "0 0 1 1 *",
            _ => text
        };
        var fields = cron.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length is not (5 or 6))
            throw new ArgumentException("Use a schedule such as 'in 30m', 'every 2h', 'weekdays at 9am', '0 9 * * *' or an ISO timestamp.");

        // croniter treats a restricted day-of-month and weekday as alternatives.
        CronExpression[] expressions = fields[2] != "*" && fields[4] != "*"
            ? [ParseFields(fields, fields[2], "*"), ParseFields(fields, "*", fields[4])]
            : [ParseFields(fields, fields[2], fields[4])];
        return new(zone, expressions: expressions, repeatHour: fields[0].StartsWith('*') || fields[1].StartsWith('*'));
    }

    private static CronExpression ParseFields(string[] fields, string day, string weekday)
    {
        // Hermes accepts optional seconds at the end, Cronos expects them at the start.
        var expression = $"{fields[0]} {fields[1]} {day} {fields[3]} {weekday}";
        var format = CronFormat.Standard;
        if (fields.Length == 6)
        {
            expression = fields[5] + " " + expression;
            format = CronFormat.IncludeSeconds;
        }
        if (!CronExpression.TryParse(expression, format, out var result))
            throw new ArgumentException("Invalid cron expression. Use minute, hour, day of month, month and day of week.");
        return result;
    }

    private static TimeZoneInfo ResolveZone(string? timeZone, TimeZoneInfo defaultZone)
    {
        if (string.IsNullOrWhiteSpace(timeZone))
            return defaultZone;
        if (TimeZoneInfo.TryFindSystemTimeZoneById(timeZone.Trim(), out var zone))
            return zone;
        throw new ArgumentException("Unknown time zone. Use an IANA name such as Europe/Warsaw.", nameof(timeZone));
    }

    private static string? NaturalCron(string text)
    {
        var words = text.Replace(',', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return null;
        var i = words[0] == "every" ? 1 : 0;
        if (i == words.Length)
            return null;

        var weekday = words[i] switch
        {
            "day" or "daily" or "everyday" => "*",
            "weekday" or "weekdays" => "1-5",
            "weekend" or "weekends" => "0,6",
            _ => null
        };
        if (weekday is null)
        {
            List<string> days = [];
            while (i < words.Length && Weekdays.TryGetValue(words[i], out var day))
            {
                if (!days.Contains(day))
                    days.Add(day);
                i++;
                if (i < words.Length && words[i] == "and")
                {
                    if (++i == words.Length || !Weekdays.ContainsKey(words[i]))
                        return null;
                }
            }
            if (days.Count == 0)
                return null;
            weekday = string.Join(',', days);
        }
        else
            i++;

        if (i < words.Length && words[i] == "at")
            i++;
        var time = string.Concat(words[i..]) switch
        {
            "noon" or "midday" => "12",
            "midnight" => "0",
            var s => s
        };
        var match = Clock().Match(time);
        if (!match.Success)
            return null;
        var hour = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minute = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        if (match.Groups[3].Success)
        {
            if (hour is < 1 or > 12)
                return null;
            hour = hour % 12 + (match.Groups[3].Value == "pm" ? 12 : 0);
        }
        return hour < 24 && minute < 60 ? FormattableString.Invariant($"{minute} {hour} * * {weekday}") : null;
    }

    internal DateTimeOffset Next(DateTimeOffset after)
    {
        if (_instant is { } instant)
            return instant;
        if (!IsCron)
            return after.ToUniversalTime().Add(_delay);

        DateTimeOffset? soonest = null;
        foreach (var expression in _expressions)
        {
            var candidate = expression.GetNextOccurrence(after, _zone);
            // Cronos repeats ranges and steps during fall-back. Hermes repeats only
            // schedules with a leading wildcard in the minute or hour field.
            while (!_repeatHour && candidate is { } next && _zone.IsAmbiguousTime(next) &&
                   next.Offset != _zone.GetAmbiguousTimeOffsets(next).Max())
                candidate = expression.GetNextOccurrence(next, _zone);

            if (candidate.HasValue && (soonest is null || candidate < soonest))
                soonest = candidate;
        }
        return soonest?.ToUniversalTime() ?? throw new ArgumentException("This schedule has no future occurrence.");
    }

    internal TimeSpan Grace(DateTimeOffset due, int? graceMinutes)
    {
        if (Once)
            return TimeSpan.FromMinutes(2);
        if (graceMinutes.HasValue)
            return TimeSpan.FromMinutes(Math.Max(2, graceMinutes.Value));
        return TimeSpan.FromSeconds(Math.Clamp((Next(due) - due).TotalSeconds / 2, 120, 7200));
    }

    internal bool Holds(Routine job, DateTimeOffset due, DateTimeOffset now)
    {
        if (!IsCron || job.Draft.JitterSeconds is not > 0)
            return false;

        // The random, profile-local routine ID and nominal slot survive restarts.
        // Leave a minute inside the grace window for dispatch and keep the original
        // slot for history, repeat accounting and missed-run calculations.
        var bound = Math.Min(job.Draft.JitterSeconds.Value, (int)Grace(due, job.Draft.GraceMinutes).TotalSeconds - 60);
        var key = Encoding.UTF8.GetBytes(FormattableString.Invariant($"{job.Id}|{due.UtcTicks}"));
        var seconds = BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(key)) % (ulong)(bound + 1);
        return now - due < TimeSpan.FromSeconds(seconds);
    }

    internal int CountMissed(DateTimeOffset due, DateTimeOffset now)
    {
        if (Once)
            return 1;
        if (!IsCron)
            return (int)Math.Min(MaxCountedSlots, (now - due).Ticks / _delay.Ticks + 1);
        var count = 0;
        for (var slot = due; slot <= now && count < MaxCountedSlots; slot = Next(slot))
            count++;
        return count;
    }

    [GeneratedRegex(@"^(?:(in|every)\s+)?([0-9]*)\s*(m|min|mins|minute|minutes|h|hr|hrs|hour|hours|d|day|days)$")]
    private static partial Regex Duration();

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}([t ][0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]{1,7})?)?(z|[+-][0-9]{2}:?[0-9]{2})?)?$")]
    private static partial Regex IsoTimestamp();

    [GeneratedRegex(@"^([0-9]{1,2})(?::([0-9]{2}))?(am|pm)?$")]
    private static partial Regex Clock();
}

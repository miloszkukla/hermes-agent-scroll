using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Hermes.Messaging;

// ScopeId includes the sender even in a shared room. The journal stores no chat names or user IDs here.
internal readonly record struct DeliveryPreferences(long? MutedUntil, bool Footer)
{
    // Null means unmuted. Zero is an indefinite mute. Positive expiries are Unix milliseconds.
    internal bool Muted => MutedUntil.HasValue;

    internal (string Reply, DeliveryPreferences State) Decide(string command, string option, long now)
    {
        if (command == ChatControl.Footer)
        {
            bool? enabled = option switch
            {
                "" => !Footer,
                "on" or "enable" or "true" or "1" => true,
                "off" or "disable" or "false" or "0" => false,
                _ => null
            };
            if (enabled == null && option is not ("status" or "?"))
                return ("Use /footer on, /footer off or /footer status. A bare /footer toggles it.", this);
            var next = this with { Footer = enabled ?? Footer };
            return ($"Reply footer is {(next.Footer ? "on" : "off")} here. Fields · selected model alias and reply time.", next);
        }

        if (option is "status" or "?")
            return (Muted ? Notice(MutedUntil!.Value, now) : "Your ordinary messages are not muted here.", this);
        if (option == "off" || option == "" && Muted)
            return ("Unmuted your ordinary messages here.", this with { MutedUntil = null });
        long until = 0;
        if (option is not ("" or "on") && !TryExpiry(option, now, out until))
            return ("Use /mute on, /mute off, /mute status or a duration such as /mute 30m, 2h or 1d.", this);
        return (Notice(until, now), this with { MutedUntil = until });
    }

    private static bool TryExpiry(string value, long now, out long until)
    {
        until = 0;
        int digits = 0;
        while (digits < value.Length && char.IsAsciiDigit(value[digits])) digits++;
        if (!long.TryParse(value.AsSpan(0, digits), NumberStyles.None, CultureInfo.InvariantCulture, out long count) || count < 1)
            return false;
        long unit = value[digits..].TrimStart() switch
        {
            "" or "m" or "min" or "mins" or "minute" or "minutes" => 60_000,
            "h" or "hr" or "hrs" or "hour" or "hours" => 3_600_000,
            "d" or "day" or "days" => 86_400_000,
            _ => 0
        };
        if (unit == 0 || count > (DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() - now) / unit) return false;
        until = now + count * unit;
        return true;
    }

    private static string Notice(long until, long now)
    {
        long minutes = (until - now + 59_999) / 60_000;
        string duration = until == 0 ? "" : minutes >= 1440 ? $" for {minutes / 1440}d {minutes % 1440 / 60}h"
            : minutes >= 60 ? $" for {minutes / 60}h {minutes % 60}m" : $" for {minutes}m";
        return $"Muted your ordinary messages here{duration}. Commands still work. Use /unmute to resume.";
    }
}

internal sealed partial class MessageLedger
{
    private DeliveryPreferences Preferences(string scope, long now)
    {
        using var read = Command("SELECT muted_until,footer FROM delivery_preferences WHERE scope=$scope", ("scope", scope));
        using var row = read.ExecuteReader();
        if (!row.Read()) return default;
        long? until = row.IsDBNull(0) ? null : row.GetInt64(0);
        return new(until == 0 || until > now ? until : null, row.GetBoolean(1));
    }

    private void SavePreferences(string scope, DeliveryPreferences state, SqliteTransaction transaction)
    {
        using var update = state == default
            ? Command("DELETE FROM delivery_preferences WHERE scope=$scope", ("scope", scope))
            : Command("""
                INSERT INTO delivery_preferences(scope,muted_until,footer) VALUES($scope,$until,$footer)
                ON CONFLICT(scope) DO UPDATE SET muted_until=excluded.muted_until, footer=excluded.footer
                """, ("scope", scope), ("until", (object?)state.MutedUntil ?? DBNull.Value), ("footer", state.Footer));
        update.Transaction = transaction;
        update.ExecuteNonQuery();
    }

    private bool Ignore(IncomingMessage message, string outcome)
    {
        using var insert = Command("""
            INSERT INTO inbox(receipt, platform, bot, state) VALUES($receipt, $platform, $bot, $state)
            ON CONFLICT(receipt) DO NOTHING
            """, ("receipt", message.Receipt), ("platform", message.Platform), ("bot", message.BotId), ("state", outcome));
        return insert.ExecuteNonQuery() != 0;
    }
}

using System.Diagnostics;

namespace Hermes.Messaging;

internal static partial class ChatControl
{
    internal static string Identity(IncomingMessage message, bool paused, bool usage, bool controls)
    {
        string scope = message.Direct ? "direct message" : "shared room";
        if (message.ThreadId != null) scope += " · thread";
        string sender = !message.Direct ? "Sender ID hidden in shared rooms."
            : message.SenderId.Length is > 0 and <= 254 &&
              message.SenderId.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '_' or ':' or '.' or '@')
                ? "Sender ID · " + message.SenderId : "Sender ID unavailable.";
        string commands = "/help /whoami /status /stop /title /resume";
        if (usage) commands += " /usage";
        if (controls) commands += " /model /personality /context /insights";
        if (paused)
            commands += " /mute status /footer status" + (controls ? " /compress --preview" : "");
        else
            commands += " /mute /unmute /footer /new" + (controls ? " /branch /retry /undo /compress" : "");
        string access = paused ? "Allowed sender · paused, inspection and stop only." : "Allowed sender · chat commands only.";
        return $"{message.Platform} · {scope}\n{sender}\n{access}\n{commands}";
    }

    internal static string WithFooter(IncomingMessage message, string reply, long started)
    {
        if (!message.ShowFooter || string.IsNullOrWhiteSpace(reply) || reply == MessagingHost.PausedReply) return reply;
        string alias = message.Model == null ? "default" :
            MessagingModels.ValidAlias(message.Model.Alias) ? message.Model.Alias : "unavailable";
        double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        return FormattableString.Invariant($"{reply}\n\nSelected model · {alias} · {seconds:0.0}s");
    }
}

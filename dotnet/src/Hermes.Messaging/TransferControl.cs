namespace Hermes.Messaging;

internal static class TransferControl
{
    internal const string Command = "transfer";
    internal const string Unsupported = "These controls require an allowed Telegram private chat.";
    internal const string Unavailable = "This transfer is unavailable. Check the original private chat and request a new review.";
    internal const string Usage = "Use /sethome to request a home review, /handoff pull to see a reviewed note, " +
        "or /handoff accept ID to start a separate chat from that note.";
    internal const string TopicHelp = "Use /topic status here. Each Telegram private topic has its own chat history. " +
        "Use /resume within the same topic. This control cannot move another chat or change Telegram settings.";

    // Reserve malformed forms too. A pasted acceptance identifier must never enter a model prompt.
    internal static bool Reserved(string text)
    {
        Span<char> name = stackalloc char[8];
        ReadOnlySpan<char> command = name[..Prefix(text, name)];
        return command.StartsWith("handoff", StringComparison.OrdinalIgnoreCase) ||
            command.StartsWith("topic", StringComparison.OrdinalIgnoreCase) ||
            command.StartsWith("sethome", StringComparison.OrdinalIgnoreCase) ||
            command.StartsWith("set-home", StringComparison.OrdinalIgnoreCase);
    }

    internal static int Prefix(string text, Span<char> name)
    {
        bool prefix = false;
        int length = 0;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) continue;
            if (length == 0 && c is '/' or '!') { prefix = true; continue; }
            if (!prefix) return 0;
            name[length++] = c;
            if (length == name.Length) break;
        }
        return length;
    }

    internal static TransferAction? Action(string text, out string argument)
    {
        argument = "";
        if (text is "/sethome" or "/set-home") return TransferAction.RequestHome;
        if (text == "/handoff pull") return TransferAction.Pull;
        const string accept = "/handoff accept ";
        if (text.Length == accept.Length + 32 && text.StartsWith(accept, StringComparison.Ordinal) &&
            MessagingTransfer.ValidId(text[accept.Length..]))
        {
            argument = text[accept.Length..];
            return TransferAction.Accept;
        }
        return null;
    }

    internal static bool Local(string text) => text is "/topic" or "/topic status" or "/topic help" or "/handoff";
}

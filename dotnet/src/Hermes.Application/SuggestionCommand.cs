using Hermes.Context;
using Hermes.Tools;

namespace Hermes.Application;

public enum SuggestionAction { List, Catalog, Accept, Dismiss, Clear, FromChat }

public sealed record SuggestionCommand(SuggestionAction Action, string? Reference = null)
{
    public static SuggestionCommand Parse(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        if (argument.Length > 512 || argument.Any(FileAccessPolicy.UnsafeControl) ||
            SecretRedactor.Redact(argument) != argument) throw Usage();
        var fields = argument.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string verb = fields.Length == 0 ? "list" : fields[0].ToLowerInvariant();
        if (fields.Length != 2)
            return new(verb switch
            {
                "list" or "pending" => SuggestionAction.List,
                "catalog" => SuggestionAction.Catalog,
                "clear" => SuggestionAction.Clear,
                "from-chat" => SuggestionAction.FromChat,
                _ => throw Usage()
            });
        return new(verb switch
        {
            "accept" or "add" or "schedule" => SuggestionAction.Accept,
            "dismiss" or "no" or "reject" => SuggestionAction.Dismiss,
            _ => throw Usage()
        }, fields[1]);
    }

    private static ArgumentException Usage() =>
        new("Use /suggestions [catalog|from-chat|accept NUMBER|dismiss NUMBER|clear]. You can also give an ID or full title.");
}

namespace Hermes.Application;

/// <summary>Local session controls. Unknown flags must never become part of a model ID.</summary>
public sealed class ModelOptionsCommand
{
    public const string Usage = "Use /model [ID|pick] [--session] [--reasoning LEVEL] or /model reset without flags.";
    public const string ReasoningUsage =
        "Use /reasoning [status|reset|none|minimal|low|medium|high|xhigh|max] [--session]. Levels depend on the configured route.";

    private ModelOptionsCommand() { }
    public string? Model { get; private init; }
    public string? Effort { get; private init; }
    public bool Pick { get; private init; }
    public bool Reset { get; private init; }
    public bool Session { get; private init; }
    public bool Reasoning { get; private init; }
    public bool Status => !Pick && !Reset && Model == null && Effort == null;

    public static ModelOptionsCommand Parse(string command, string? arguments = null)
    {
        bool reasoning = command.Equals("/reasoning", StringComparison.OrdinalIgnoreCase);
        var usage = reasoning ? ReasoningUsage : Usage;
        if (!reasoning && !command.Equals("/model", StringComparison.OrdinalIgnoreCase) ||
            arguments is { Length: > 1024 } || arguments != null && WorkspaceReferences.HasHiddenControls(arguments))
            throw new ArgumentException(usage);
        string? value = null, effort = null;
        bool session = false;
        string[] words = (arguments ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            switch (words[i].ToLowerInvariant())
            {
                case "--session" when !session:
                    session = true;
                    break;
                case "--reasoning" when !reasoning && effort == null && i + 1 < words.Length:
                    effort = Level(words[++i]);
                    break;
                case "--global" or "--provider" or "--once" or "--refresh" or "--runtime":
                    throw new ArgumentException("Only a session change on the configured provider is supported. " + usage);
                default:
                    if (value != null || words[i].StartsWith('-')) throw new ArgumentException(usage);
                    value = words[i];
                    break;
            }
        }
        var name = value?.ToLowerInvariant();
        if (reasoning)
        {
            if (name is "show" or "hide" or "full" or "clamp")
                throw new ArgumentException("Hidden reasoning display is unavailable. " + usage);
            if (name is null or "status") return new() { Reasoning = true };
            if (name is "reset" or "default") return new() { Reasoning = true, Reset = true };
            return new() { Reasoning = true, Effort = Level(name), Session = session };
        }
        if (name == "reset")
            return words.Length == 1 ? new() { Reset = true } : throw new ArgumentException(Usage);
        if (name == null && effort != null) throw new ArgumentException(Usage);
        if (name == "pick" || name == null && session)
            return new() { Pick = true, Effort = effort, Session = session };
        if (value != null) ValidateId(value);
        return new() { Model = value, Effort = effort, Session = session };
    }

    public ModelOptionsCommand Select(string model)
    {
        if (Reasoning || !(Status || Pick)) throw new InvalidOperationException(Usage);
        ValidateId(model);
        return new() { Model = model, Effort = Effort, Session = Session };
    }

    internal static void ValidateId(string model)
    {
        if (model.Length is 0 or > 512 || !char.IsAsciiLetterOrDigit(model[0]) ||
            model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_' or ':' or '/')) ||
            model.Contains("//", StringComparison.Ordinal) || model.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Choose a model ID on the configured provider. " + Usage);
    }

    internal static bool IsLevel(string? value) => value is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max";

    private static string Level(string value)
    {
        string level = value.ToLowerInvariant();
        if (level is "off" or "disabled" or "false") return "none";
        return IsLevel(level) ? level : throw new ArgumentException(ReasoningUsage);
    }
}

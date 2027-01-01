using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application;

internal sealed record GoalContractRequest(string SessionId, string? Workspace, string? Model, long ExpectedRevision,
    GoalCommand Command, IReadOnlyList<string>? Criteria = null)
{
    public override string ToString() => "Goal contract review";
}

internal delegate Task<SessionGoal?> GoalContractHandler(GoalContractRequest request, Func<bool> current,
    ApprovalHandler approval, CancellationToken token);

public sealed partial record GoalCommand
{
    private static string? Field(string label) => label.Trim().ToLowerInvariant() switch
    {
        "goal" or "done" or "done when" or "outcome" => "outcome",
        "verify" or "verification" or "verified by" or "evidence" or "proof" => "verification",
        "constraints" or "constraint" or "preserve" or "must not" or "do not change" => "constraints",
        "boundaries" or "boundary" or "scope" or "allowed" or "files" => "boundaries",
        "stop when" or "stop_when" or "blocked" or "stop if blocked" or "give up when" => "stop_when",
        _ => null
    };

    // Recognize control-shaped input before autosave, history, queuing or indirect dispatch.
    internal static bool IsContractControl(string text)
    {
        var (command, argument) = Parts(text);
        if (command != "/goal") return false;
        var (verb, rest) = Parts(argument);
        if (verb is "contract" or "draft") return true;
        if (verb == "--") return false;
        if (verb == "set") argument = rest;
        if (verb == "--max-turns") argument = Parts(rest).Body;
        return argument.ReplaceLineEndings("\n").Split('\n').Any(line =>
            line.IndexOf(':') is > 0 and var colon && Field(line[..colon]) != null);
    }

    private static GoalCommand WithFields(GoalAction action, string input, int? turns)
    {
        List<string> headline = [];
        Dictionary<string, string> fields = new(StringComparer.Ordinal);
        foreach (var raw in input.ReplaceLineEndings("\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            int colon = line.IndexOf(':');
            if (colon < 1 || Field(line[..colon]) is not { } key)
            {
                headline.Add(line);
                continue;
            }
            string value = line[(colon + 1)..].Trim();
            if (value.Length == 0) throw new ArgumentException("Supply text after each completion contract label.");
            fields[key] = fields.TryGetValue(key, out var previous) ? previous + " " + value : value;
        }
        if (fields.Count == 0) return new(action, input, turns);
        string title = headline.Count > 0 ? string.Join(" ", headline) : fields.GetValueOrDefault("outcome", "");
        if (string.IsNullOrEmpty(title)) throw new ArgumentException("Include a goal headline or an outcome.");
        string Value(string key) => fields.GetValueOrDefault(key, "");
        var contract = new GoalContract(Value("outcome"), Value("verification"), Value("constraints"),
            Value("boundaries"), Value("stop_when"));
        contract.Validate();
        return new(action, title, turns) { Contract = contract };
    }

    internal static GoalContract? EditContract(GoalContract? original, string input, bool preview = false)
    {
        var (key, text) = Parts(input);
        bool clear = key == "clear";
        if (clear && text == "") return null;
        if (clear) (key, text) = (text.ToLowerInvariant(), "");
        if (!clear && text.Length == 0) throw new ArgumentException("Supply a value or use /goal contract clear FIELD.");
        var contract = original ?? new GoalContract();
        contract = key switch
        {
            "outcome" => contract with { Outcome = text },
            "verification" => contract with { Verification = text },
            "constraints" => contract with { Constraints = text },
            "boundaries" => contract with { Boundaries = text },
            "stop_when" => contract with { StopWhen = text },
            _ => throw new ArgumentException("Choose outcome, verification, constraints, boundaries or stop_when.")
        };
        if (clear && (preview || contract == new GoalContract())) return null;
        contract.Validate();
        return contract;
    }
}

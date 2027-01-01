using System.Globalization;
using Hermes.Storage;

namespace Hermes.Application;

public enum GoalAction { Show, Set, Start, Edit, Add, Remove, ClearCriteria, Pause, Resume, Clear, Draft, Contract, ContractEdit }

/// <summary>Parse before creating a conversation. A malformed control must never become a paid prompt.</summary>
public sealed partial record GoalCommand(GoalAction Action, string Text = "", int? Turns = null, int? Index = null)
{
    public GoalContract? Contract { get; init; }

    public const string Help = "/goal [--max-turns N] OBJECTIVE   /goal set TEXT   /goal edit TEXT\n" +
        "/goal draft OBJECTIVE   /goal contract [FIELD VALUE|clear [FIELD]]\n" +
        "Fields   outcome, verification, constraints, boundaries, stop_when\n" +
        "/goal show   /goal pause   /goal resume [N]   /goal clear\n" +
        "/subgoal add TEXT   /subgoal remove N|all   /subgoal list";

    private static (string First, string Body) Parts(string value)
    {
        string[] words = value.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (words.FirstOrDefault()?.ToLowerInvariant() ?? "", words.ElementAtOrDefault(1) ?? "");
    }

    private static int Budget(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var turns) && turns is >= 1 and <= 250
            ? turns : throw new ArgumentException("Choose a goal budget of 1–250 turns.");

    public static GoalCommand Parse(string argument, bool subgoal = false)
    {
        argument = argument.Trim();
        var (verb, rest) = Parts(argument);
        if (subgoal)
            return verb switch
            {
                "" or "list" or "show" when rest == "" => new(GoalAction.Show),
                "add" when rest != "" => new(GoalAction.Add, rest),
                "clear" when rest == "" => new(GoalAction.ClearCriteria),
                "remove" or "rm" when rest.Equals("all", StringComparison.OrdinalIgnoreCase) => new(GoalAction.ClearCriteria),
                "remove" or "rm" when int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index >= 1 =>
                    new(GoalAction.Remove, Index: index),
                _ => throw new ArgumentException("Use /subgoal add TEXT, /subgoal remove N|all or /subgoal list.")
            };
        switch (verb)
        {
            case "": case "status": case "show": case "subgoals":
                if (rest == "") return new(GoalAction.Show);
                break;
            case "pause":
                if (rest == "") return new(GoalAction.Pause);
                break;
            case "resume": case "continue": case "unpause":
                return new(GoalAction.Resume, Turns: rest == "" ? null : Budget(rest));
            case "clear": case "stop": case "cancel": case "done":
                if (rest == "") return new(GoalAction.Clear);
                break;
            case "add": case "remove": return Parse(argument, true);
            case "edit":
                if (rest != "") return new(GoalAction.Edit, rest);
                break;
            case "draft":
                if (rest.Length > 0) return new(GoalAction.Draft, rest);
                throw new ArgumentException("Use /goal draft OBJECTIVE to review a proposed completion contract.");
            case "contract":
                if (rest == "") return new(GoalAction.Contract);
                _ = EditContract(null, rest, preview: true);
                return new(GoalAction.ContractEdit, rest);
            case "gate": case "wait": case "unwait":
                throw new ArgumentException("Shell gates and process waits are unavailable. Use /goal set and /subgoal add.");
            case "set": case "--": case "--max-turns":
                int? turns = null;
                if (verb == "--max-turns")
                {
                    var (count, objective) = Parts(rest);
                    turns = Budget(count);
                    rest = objective;
                }
                if (verb == "--" && rest != "") return new(GoalAction.Start, rest);
                if (rest != "") return WithFields(verb == "set" ? GoalAction.Set : GoalAction.Start, rest, turns);
                break;
            default:
                if (!verb.StartsWith('-')) return WithFields(GoalAction.Start, argument, null);
                break;
        }
        throw new ArgumentException("Check the goal command. Use /goal -- TEXT for a literal objective.\n" + Help);
    }

    public SessionGoal? Apply(AgentHost host, string id, SessionGoal? expected)
    {
        if (Contract != null || Action is GoalAction.Draft or GoalAction.Contract or GoalAction.ContractEdit)
            throw new InvalidOperationException("Use the attended goal contract review.");
        if (expected != null && id != expected.SessionId) throw new InvalidOperationException("The selected conversation changed.");
        if (Action == GoalAction.Show) return expected;
        if (Action is GoalAction.Set or GoalAction.Start)
            return host.SaveGoal(id, expected?.Revision ?? 0, Text, [], Turns ?? AgentHost.DefaultGoalTurns, replace: true);
        var goal = expected ?? throw new InvalidOperationException("Set a goal first with /goal OBJECTIVE.");
        switch (Action)
        {
            case GoalAction.Resume: return goal;
            case GoalAction.Pause: return host.PauseGoal(id, goal.Revision);
            case GoalAction.Clear:
                host.ClearGoal(id, goal.Revision);
                return null;
        }
        var criteria = goal.Criteria.ToList();
        string objective = goal.Objective;
        switch (Action)
        {
            case GoalAction.Edit: objective = Text; break;
            case GoalAction.Add: criteria.Add(Text); break;
            case GoalAction.ClearCriteria: criteria.Clear(); break;
            case GoalAction.Remove:
                if (Index is not int index || index < 1 || index > criteria.Count)
                    throw new ArgumentException("Choose a criterion number from /subgoal list.");
                criteria.RemoveAt(index - 1);
                break;
            default: throw new ArgumentException("Unknown goal action.");
        }
        return host.SaveGoal(id, goal.Revision, objective, criteria, goal.MaxTurns);
    }
}

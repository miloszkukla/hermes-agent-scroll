using System.Text;
using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private sealed record ProposedGoal(string Text, IReadOnlyList<string> Criteria, int Turns, GoalContract? Contract,
        bool Replace)
    {
        public override string ToString() => "Proposed goal";
    }

    private static InvalidOperationException ContractChanged() =>
        new("The goal review is no longer current. Reopen the same idle private chat and check its saved provider and goal.");

    private static string ContractText(string text, IReadOnlyList<string> secrets)
    {
        if (text.Length > 32_768 || Encoding.UTF8.GetByteCount(text) > 32_768 || text.Count(c => c == '\n') >= 256 ||
            text.Any(c => char.IsControl(c) && c != '\n') || WorkspaceReferences.HasHiddenControls(text) ||
            SecretRedactor.Redact(text, secrets) != text)
            throw new InvalidOperationException("The complete goal review cannot be displayed safely. Check its length and remove private values.");
        return text;
    }

    private static string DescribeContractGoal(ProposedGoal goal, IReadOnlyList<string> secrets)
    {
        static string Indent(string value) => "    " + value.Replace("\n", "\n    ");
        var text = new StringBuilder("Objective\n").Append(Indent(goal.Text))
            .Append("\nTurn limit   ").Append(goal.Turns);
        if (goal.Contract != null)
            text.Append("\nCompletion contract\n").Append(Indent(goal.Contract.Describe()));
        else text.Append("\nNo completion contract");
        if (goal.Criteria.Count > 0)
        {
            text.Append("\nAdditional success criteria");
            for (int i = 0; i < goal.Criteria.Count; i++)
                text.Append('\n').Append(Indent($"{i + 1}. {goal.Criteria[i]}"));
        }
        else text.Append("\nNo additional success criteria");
        return ContractText(text.ToString(), secrets);
    }

    private ApprovalRequest ReviewContractSave(SessionGoal? previous, ProposedGoal proposed, string[] secrets)
    {
        var before = previous == null ? "No existing goal" :
            $"Current goal   {previous.Status}   ·   {previous.TotalTurns} lifetime turns\n" +
            DescribeContractGoal(new(previous.Objective, previous.Criteria, previous.MaxTurns, previous.Contract, false), secrets);
        string effect = proposed.Replace ? "This replaces the entire goal and resets its turn counts." :
            previous?.MaxTurns != proposed.Turns ? "A new limit resets the current budget. Lifetime usage remains." :
            "Usage and remaining turns stay with this goal.";
        string text = $"Profile   {Profile.Name}\n\n{before}\n\nProposed goal   Paused\n" +
            DescribeContractGoal(proposed, secrets) +
            $"\n\n{effect}\nSaving makes this goal available to future runs in this private chat. " +
            "Verification text is descriptive. Saving starts no work. Review again before running.";
        return new("goal_contract_save", "Save this paused goal?", ContractText(text, secrets));
    }

    private ApprovalRequest ReviewContractSend(string text, ProviderOptions route, string[] secrets, bool portal)
    {
        string authentication = portal ? "Current Nous sign-in" :
            route.ApiKey == null ? "No provider key" : "Configured credential variable";
        string details = $"Profile   {Profile.Name}\nModel   {route.Model}\nEndpoint   {route.BaseUrl}\n" +
            $"Protocol   {route.Kind}\nAuthentication   {authentication}\n\nObjective\n    {text}\n\n" +
            $"One model request of up to {route.MaxOutputTokens} output tokens. Charges may apply. " +
            "Only this objective and drafting instructions are sent. No history, workspace files, tools, fallback or retries. " +
            "A separate review is required to save any proposed goal.";
        return new("goal_draft_send", "Ask the selected model to draft a completion contract?", ContractText(details, secrets));
    }

    private ProposedGoal ProposedContract(GoalContractRequest request, SessionGoal? previous, GoalContract? generated)
    {
        var command = request.Command;
        var proposed = command.Action switch
        {
            GoalAction.Draft when generated != null && request.Criteria == null =>
                new ProposedGoal(command.Text, [], DefaultGoalTurns, generated, true),
            GoalAction.Start or GoalAction.Set =>
                new(command.Text, request.Criteria ?? [], command.Turns ?? DefaultGoalTurns, command.Contract, true),
            GoalAction.Edit when previous != null && request.Criteria != null =>
                new(command.Text, request.Criteria, command.Turns ?? previous.MaxTurns, command.Contract, false),
            GoalAction.ContractEdit when previous != null =>
                new(previous.Objective, previous.Criteria, previous.MaxTurns,
                    GoalCommand.EditContract(previous.Contract, command.Text), false),
            _ => throw new ArgumentException("Choose a private goal before changing its completion contract.")
        };
        if (proposed.Turns is < 1 or > 250 || proposed.Text.Trim() != proposed.Text ||
            proposed.Criteria.Any(c => string.IsNullOrEmpty(c) || c.Trim() != c))
            throw new ArgumentException("Check the goal, criteria and turn budget.");
        if (command.Action == GoalAction.ContractEdit && proposed.Contract == previous?.Contract)
            throw new ArgumentException("This change leaves the completion contract unchanged.");
        ValidateGoal(proposed.Text, proposed.Criteria);
        proposed.Contract?.Validate();
        return proposed;
    }
}

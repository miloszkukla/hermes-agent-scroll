using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static Func<GoalContract?> AddGoalContractFields(Sheet sheet, GoalContract? contract)
    {
        var heading = Ui.Label("Completion contract", "section");
        heading.VerticalAlignment = VerticalAlignment.Center;
        var clear = new Button { Content = "Clear fields", Classes = { "outline" } };
        sheet.Form.Children.Add(Ui.Columns(heading, clear, "*,Auto"));
        sheet.Form.Children.Add(Ui.Label("Optional. Use one line per field, up to 1,000 characters each and 3,000 total. " +
            "These instructions grant no permissions. Save changes to apply them.", "muted"));
        TextBox Field(string name, string label, string hint, string? value)
        {
            var input = Ui.Input(value, hint, 2);
            input.Name = "Goal" + name;
            sheet.Form.Children.Add(Ui.Field(label, input));
            return input;
        }
        var outcome = Field("Outcome", "Outcome", "What counts as done?", contract?.Outcome);
        var verification = Field("Verification", "Verification", "What evidence should confirm success?", contract?.Verification);
        var constraints = Field("Constraints", "Constraints", "What must remain unchanged?", contract?.Constraints);
        var boundaries = Field("Boundaries", "Boundaries", "Which files or areas are in scope?", contract?.Boundaries);
        var stop = Field("StopWhen", "Stop when", "When should the agent stop and ask for help?", contract?.StopWhen);
        clear.Click += (_, _) =>
        {
            outcome.Text = verification.Text = constraints.Text = boundaries.Text = stop.Text = "";
            outcome.Focus();
        };
        return () =>
        {
            var value = new GoalContract(outcome.Text?.Trim() ?? "", verification.Text?.Trim() ?? "",
                constraints.Text?.Trim() ?? "", boundaries.Text?.Trim() ?? "", stop.Text?.Trim() ?? "");
            return value == new GoalContract() ? null : value;
        };
    }
}

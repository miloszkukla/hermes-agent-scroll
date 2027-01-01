using Avalonia.Controls;
using Hermes.Code;

namespace Hermes.Desktop.Views;

internal sealed class CodeEditor
{
    private readonly CheckBox _enabled;
    private readonly TextBox _interpreter;
    private readonly NumericUpDown _timeout;
    private readonly NumericUpDown _limit;

    public StackPanel Form { get; } = new() { Spacing = 8 };
    public CodeOptions? Value => _enabled.IsChecked != true ? null :
        new(_interpreter.Text?.Trim() ?? "", (int)(_timeout.Value ?? 300), (int)(_limit.Value ?? 50));

    public CodeEditor(CodeOptions? original)
    {
        _enabled = new CheckBox { Content = "Offer local Python execution to the agent", IsChecked = original != null };
        _interpreter = Ui.Input(original?.Interpreter, "Absolute path to Python 3");
        _timeout = new NumericUpDown { Minimum = 1, Maximum = 600, Value = original?.TimeoutSeconds ?? 300 };
        _limit = new NumericUpDown { Minimum = 0, Maximum = 50, Value = original?.MaxToolCalls ?? 50 };
        var fields = new StackPanel { IsVisible = original != null, Spacing = 10 };
        fields.Children.Add(Ui.Label("Approved Python runs under your account with access to local files and the network. A program can change files outside your project. Read the entire script before approving.", "muted"));
        fields.Children.Add(Ui.Field("Python interpreter", _interpreter, "Available in Ask mode for a local project with Terminal enabled. Docker and SSH turn this tool off."));
        fields.Children.Add(Ui.Columns(Ui.Field("Timeout in seconds", _timeout), Ui.Field("Tool calls per script", _limit)));
        _enabled.IsCheckedChanged += (_, _) => fields.IsVisible = _enabled.IsChecked == true;
        Form.Children.Add(_enabled);
        Form.Children.Add(fields);
    }
}

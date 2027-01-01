using System.Text;
using System.Text.RegularExpressions;
using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli.Tests;

internal sealed class TerminalGoalFixture : StringWriter, ITerminalReviewFixture
{
    internal const string Objective = "Review the release archives";
    internal const string Draft = "/goal draft " + Objective;
    internal const string Hidden = "synthetic-failure-do-not-display";
    internal static readonly GoalContract Proposal = new("Both archives are ready", "Read both file lists",
        "Preserve the changelog", "Only the release folder", "An archive is absent");

    internal CliFixture Home { get; } = new();
    public bool Foreground { get; set; } = true;
    public (int Width, int Height) Size { get; set; } = (144, 48);
    internal List<string> Screens { get; } = [];
    internal List<string> Codes { get; } = [];
    internal List<GoalContractRequest> Requests { get; } = [];
    internal GoalContractHandler? Handler { get; set; }
    internal Func<int, string, string>? Answer { get; set; }
    internal string? Tail { get; init; }
    internal int Sent { get; private set; }
    internal int Saved { get; private set; }
    internal CliApplication App { get; private set; } = null!;
    private readonly Queue<ConsoleKeyInfo> _batch = [];
    private readonly Queue<string> _lines = [];
    private StringBuilder? _view;

    internal TerminalGoalFixture()
    {
        Home.Profile.Save(Home.Profile.Load() with { KeyVariable = "", BaseUrl = "http://127.0.0.1:1/v1" });
        Handler = ProposeAsync;
    }

    private void Buffer(string input)
    {
        foreach (char c in input)
            _batch.Enqueue(new(c, c switch
            {
                '\r' or '\n' => ConsoleKey.Enter, '\u001b' => ConsoleKey.Escape, '\b' => ConsoleKey.Backspace, _ => 0
            }, false, c == '\n', false));
    }

    private ConsoleKeyInfo Read()
    {
        if (_batch.Count == 0)
        {
            if (!_lines.TryDequeue(out var line)) return new('\u0004', ConsoleKey.D, false, false, true);
            Buffer(line + "\r");
        }
        return _batch.Dequeue();
    }

    public override void Write(string? value)
    {
        if (value?.Contains("\u001b[?1049h", StringComparison.Ordinal) == true)
        {
            _view = new();
            return;
        }
        if (value?.Contains("\u001b[?1049l", StringComparison.Ordinal) == true && _view != null)
        {
            Screens.Add(_view.ToString());
            _view = null;
            return;
        }
        if (_view == null) base.Write(value);
    }

    public override void Write(char value)
    {
        if (_view == null) base.Write(value);
    }

    public override void WriteLine(string? value)
    {
        if (_view == null)
        {
            base.WriteLine(value);
            return;
        }
        var challenge = Regex.Match(value ?? "", @"^Type ((GOAL|NEXT) [A-F0-9]{6}) to ");
        if (!challenge.Success)
        {
            _view.AppendLine(value);
            return;
        }
        string code = challenge.Groups[1].Value;
        Codes.Add(code);
        string response = Answer?.Invoke(Codes.Count, code) ?? code;
        if (response != "wait") Buffer(response + "\r" + Tail);
    }

    internal async Task<CliResult> RunAsync(string[] lines, params string[] args)
    {
        foreach (var line in lines) _lines.Enqueue(line);
        _lines.Enqueue("/exit");
        using var input = new StringReader("");
        using var output = new StringWriter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Home.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        App = new CliApplication(input, output, this, true, Home.CreateProvider)
        {
            InputKeys = new(Read, () => _batch.Count > 0),
            GoalFixture = this,
            GoalReview = Handler
        };
        int code = await App.RunAsync(["--home", Home.Root, "chat", .. args], stop.Token);
        return new(code, output.ToString(), ToString());
    }

    internal static ApprovalRequest Send(string objective = Objective) =>
        new("goal_draft_send", "Send one objective?", "Profile   default\nModel   stored-model\n" + objective);

    internal static ApprovalRequest Save(GoalContract? proposal = null) =>
        new("goal_contract_save", "Save paused goal?", "Profile   default\n" + (proposal ?? Proposal).Describe());

    private async Task<SessionGoal?> ProposeAsync(GoalContractRequest request, Func<bool> current,
        ApprovalHandler approve, CancellationToken token)
    {
        Requests.Add(request);
        if (!current()) throw new InvalidOperationException(Hidden);
        if (request.Command.Action == GoalAction.Draft)
        {
            if (!await approve(Send(request.Command.Text), token)) return null;
            Sent++;
        }
        var contract = request.Command.Contract ?? Proposal;
        if (!current() || !await approve(Save(contract), token)) return null;
        token.ThrowIfCancellationRequested();
        if (!current()) throw new InvalidOperationException(Hidden);
        Saved++;
        return new SessionGoal(request.SessionId, Objective, [], GoalStatus.Paused, 0,
            request.Command.Turns ?? 5, 0, request.ExpectedRevision + 1, null, null, null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow) { Contract = contract };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Home.Dispose();
        base.Dispose(disposing);
    }
}

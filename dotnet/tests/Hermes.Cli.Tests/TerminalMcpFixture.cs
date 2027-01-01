using System.Text;
using System.Text.RegularExpressions;
using Hermes.Application;
using Hermes.Core;
using Hermes.Mcp;

namespace Hermes.Cli.Tests;

internal sealed class TerminalMcpFixture : StringWriter, ITerminalMcpFixture
{
    internal const string Hidden = "untrusted-mcp-detail";
    internal const string Launch = "/synthetic/local-review-only";
    internal const string HeaderName = "MCP_HEADER_VARIABLE";
    internal const string Manage = "/mcp manage";
    internal const string Recovery = ".hermes-mcp-00000000000000000000000000000000.tmp";
    private readonly CliFixture _home = new();
    private readonly Queue<ConsoleKeyInfo> _batch = [];
    private readonly Queue<string> _lines = [];
    private readonly Queue<string> _choices = [];
    private StringBuilder? _view;
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

    internal TerminalMcpFixture()
    {
        _home.Profile.Save(_home.Profile.Load() with { KeyVariable = "HERMES_UNSET_SYNTHETIC_PICKER" });
    }

    public bool Foreground { get; set; } = true;
    public (int Width, int Height) Size { get; set; } = (144, 48);
    internal CliFixture Home => _home;
    internal AgentHost? TestHost { get; set; }
    internal int Opened { get; private set; }
    internal int Disposed { get; private set; }
    internal int Choices { get; private set; }
    internal int Decisions { get; private set; }
    internal int Pages { get; private set; }
    internal string? Session { get; private set; }
    internal string? Workspace { get; private set; }
    internal bool GroupEnabled { get; init; } = true;
    internal string? Fault { get; init; }
    internal Func<int, string, string>? Answer { get; set; }
    internal Action<int>? WhenChoosing { get; set; }
    internal Action? DuringProbe { get; set; }
    internal List<string> Screens { get; } = [];
    internal List<string> Calls { get; } = [];
    internal List<string> Approved { get; } = [];
    internal IReadOnlyList<string>? Selected { get; private set; }
    internal bool? Enabled { get; private set; }
    internal string? StaleInput { get; set; }
    internal string? Tail { get; set; }
    internal Task<bool>? Abandoned { get; private set; }
    internal Func<bool>? Current { get; private set; }
    internal ApprovalHandler? Last { get; private set; }
    internal McpOverview Inventory { get; init; } = new(true, [
        new("notes", true, true, 3, true, false), new("quiet", false, false, 0, false, true),
        new("remote", false, true, null, false, false)]);
    internal McpToolList Catalog { get; init; } = new([
        new("Search", true), new("search", false), new("list_resources", true),
        new("read_resource", false, "list_resources")], 1);

    internal void Cancel() => _stop.Cancel();

    private void Buffer(string input)
    {
        foreach (char c in input)
            _batch.Enqueue(new(c, c switch
            {
                '\r' => ConsoleKey.Enter, '\u001b' => ConsoleKey.Escape, '\b' => ConsoleKey.Backspace, _ => 0
            }, false, false, false));
    }

    private ConsoleKeyInfo Read()
    {
        if (_batch.Count == 0)
        {
            if (!_lines.TryDequeue(out var line)) return new('\u0004', ConsoleKey.D, false, false, true);
            Buffer(line + "\r");
            if (line == Manage && StaleInput != null) Buffer(StaleInput);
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
        var challenge = Regex.Match(value ?? "", @"^Type ((MCP|NEXT) [A-F0-9]{6}) to ");
        if (challenge.Success)
        {
            string expected = challenge.Groups[1].Value;
            if (expected.StartsWith("NEXT ", StringComparison.Ordinal))
            {
                Pages++;
                Buffer(expected + "\r");
                return;
            }
            Decisions++;
            string response = Answer?.Invoke(Decisions, expected) ?? expected;
            if (response != "wait") Buffer(response + "\r" + Tail);
            return;
        }
        _view.AppendLine(value);
        if (value is "Server number or Enter to cancel." or "Action number or Enter to cancel." or
            "Tool numbers (1,3) or 0 for none. Enter alone cancels.")
        {
            Choices++;
            WhenChoosing?.Invoke(Choices);
            Buffer((_choices.TryDequeue(out var choice) ? choice : "") + "\r");
        }
    }

    internal async Task<CliResult> RunAsync(string[] choices, string[]? lines = null, string[]? args = null, bool attended = true)
    {
        foreach (var choice in choices) _choices.Enqueue(choice);
        foreach (var line in lines ?? [Manage]) _lines.Enqueue(line);
        _lines.Enqueue("/exit");
        using var input = new StringReader("");
        using var output = new StringWriter();
        var app = new CliApplication(input, output, this, attended, _home.CreateProvider)
        {
            GetApiKey = () => _home.ApiKey,
            InputKeys = new(Read, () => _batch.Count > 0),
            McpFixture = this
        };
        _stop.CancelAfter(TimeSpan.FromSeconds(12));
        int code = await app.RunAsync(["--home", _home.Root, "chat", .. args ?? []], _stop.Token);
        return new(code, output.ToString(), ToString());
    }

    public Task<McpManager> OpenAsync(string? sessionId, string? workspace, Func<bool> current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Opened++;
        Session = sessionId;
        Workspace = workspace;
        Current = current;
        if (!current() || Fault == "open") throw new InvalidOperationException(Hidden);
        if (TestHost != null) return TestHost.OpenMcpManagerAsync(sessionId, workspace, current, token);
        return Task.FromResult<McpManager>(new Manager(this));
    }

    private sealed class Manager(TerminalMcpFixture fixture) : McpManager
    {
        internal override McpOverview Inventory => fixture.Inventory;
        internal override bool GroupEnabled => fixture.GroupEnabled;
        internal override string ProfileName => fixture.Fault == "profile" ? Hidden : "default";
        private McpServerInfo? _server;
        private bool _disposed;

        private async Task<bool> ReviewAsync(string name, McpServerInfo server, string content, ApprovalHandler approval, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (_disposed || fixture.Current?.Invoke() != true || !Inventory.Servers.Any(item => ReferenceEquals(item, server)))
                throw new InvalidOperationException(Hidden);
            fixture.Last = approval;
            if (fixture.Fault == "skip") return true;
            if (fixture.Fault == "long") content += "\n" + string.Join('\n', Enumerable.Range(1, 80).Select(i => "Review item " + i));
            var serverName = fixture.Fault == "mismatch" ? Hidden : server.Name;
            string details = $"Profile   {ProfileName}\nServer   {serverName}\n{content}";
            if (fixture.Fault == "hidden") details += "\u001b[2J" + Hidden;
            if (fixture.Fault == "oversized") details += new string('x', 32 * 1024);
            if (fixture.Fault == "lines") details += new string('\n', 256);
            var request = new ApprovalRequest(fixture.Fault == "wrong" ? "unrelated" : name, "Review this action?", details);
            if (fixture.Fault == "abandon")
            {
                fixture.Abandoned = approval(request, token);
                return false;
            }
            bool granted = await approval(request, token);
            if (fixture.Fault == "twice") await approval(request, token);
            if (granted) fixture.Approved.Add(name);
            return granted;
        }

        internal override async Task<McpToolList?> ProbeAsync(McpServerInfo server, ApprovalHandler approval, CancellationToken token)
        {
            _server = server;
            fixture.Calls.Add("probe " + server.Name);
            if (!await ReviewAsync("mcp_connect", server, Launch + "\n" + HeaderName, approval, token)) return null;
            fixture.DuringProbe?.Invoke();
            if (fixture.Fault == "failure") throw new IOException(Hidden);
            if (fixture.Fault == "wait") await Task.Delay(TimeSpan.FromSeconds(5), token);
            return fixture.Catalog;
        }

        internal override async Task<bool> SetEnabledAsync(McpServerInfo server, bool enabled, ApprovalHandler approval, CancellationToken token)
        {
            fixture.Calls.Add("state " + server.Name);
            if (!await ReviewAsync("mcp_policy", server, "Enabled   " + enabled, approval, token)) return false;
            if (fixture.Fault == "recovery") throw new McpPolicyFile.RecoveryNeeded(Recovery);
            fixture.Enabled = enabled;
            return true;
        }

        internal override async Task<bool> SelectToolsAsync(McpServerInfo server, McpToolList probe, IReadOnlyList<string> selected,
            ApprovalHandler approval, CancellationToken token)
        {
            if (!ReferenceEquals(server, _server) || !ReferenceEquals(probe, fixture.Catalog)) throw new InvalidOperationException(Hidden);
            fixture.Calls.Add("select " + server.Name);
            if (!await ReviewAsync("mcp_policy", server, "Selected   " + string.Join(',', selected), approval, token)) return false;
            fixture.Selected = selected;
            return true;
        }

        public override void Dispose()
        {
            _disposed = true;
            fixture.Disposed++;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop.Dispose();
            _home.Dispose();
        }
        base.Dispose(disposing);
    }
}

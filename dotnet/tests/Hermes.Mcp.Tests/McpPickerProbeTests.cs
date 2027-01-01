using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Mcp.Fixture;
using Xunit;

namespace Hermes.Mcp.Tests;

public sealed partial class McpTests
{
    private static string ProbeProfile(object target, bool enabled = true, object? sibling = null)
    {
        Dictionary<string, object> servers = new() { ["fixture-name"] = target };
        if (sibling != null) servers.Add("sibling", sibling);
        return JsonSerializer.Serialize(new { enabled, mcp_servers = servers });
    }

    private Task<McpToolList?> Probe(string json, ApprovalHandler? approve = null,
        Func<string, string>? redact = null, Action? current = null, CancellationToken? token = null,
        string name = "fixture-name") =>
        McpSession.ProbeToolsAsync(json, name, approve ?? Approve, redact ?? (s => s),
            current ?? (() => { }), token ?? TestToken);

    [Fact]
    public async Task McpPickerProbeListsOnlyEligibleNamesAndHonorsOriginalMapping()
    {
        var policy = new
        {
            include = new[] { "echo-*", "d?tails", "failed", "unsafe*", "пример" },
            exclude = "f*",
            selected = new[] { "details", "failed", "unsafe", "gone" }
        };
        var json = ProbeProfile(ProcessServer(tools: policy),
            sibling: ProcessServer(env: new { FIXTURE_TOKEN = "${env:HERMES_MCP_NOT_SET}" }));
        var result = await Probe(json);
        Assert.NotNull(result);
        var request = Assert.Single(_approvals);
        Assert.Equal("mcp_connect", request.ToolName);
        Assert.Contains("fixture-name", request.Description);
        Assert.Contains("account's permissions", request.Details);
        Assert.Contains("separate approval", request.Details);
        Assert.Contains(JsonSerializer.Serialize(Dotnet), request.Details);
        Assert.Contains(JsonSerializer.Serialize(typeof(FakeServer).Assembly.Location), request.Details);
        Assert.Contains(JsonSerializer.Serialize(_home.FullName), request.Details);
        Assert.DoesNotContain("sibling", request.Details);
        Assert.DoesNotContain("HERMES_MCP_NOT_SET", request.Details);
        Assert.DoesNotContain('\r', request.Details);
        Assert.InRange(Encoding.UTF8.GetByteCount(request.Description + "\n" + request.Details), 1, 31_500);
        Assert.Equal([new McpToolInfo("echo-value", false), new McpToolInfo("details", true)], result.Tools);
        Assert.Equal(3, result.Unavailable);
        var lines = await File.ReadAllLinesAsync(Log, TestToken);
        var calls = lines.Skip(1).Select(line => JsonSerializer.Deserialize<JsonElement>(line)
            .GetProperty("method").GetString()!).ToArray();
        Assert.Equal(["initialize", "notifications/initialized", "tools/list", "tools/list"], calls);
        int pid = JsonSerializer.Deserialize<JsonElement>(lines[0]).GetProperty("started").GetInt32();
        try
        {
            using var child = Process.GetProcessById(pid);
            Assert.True(child.HasExited);
        }
        catch (ArgumentException) { } // Already reaped.
        Assert.False(File.Exists(Profile));
    }

    [Theory]
    [InlineData(true, false, "fixture-name")]
    [InlineData(false, true, "fixture-name")]
    [InlineData(true, true, "Fixture-name")]
    [InlineData(true, true, "absent")]
    public async Task McpPickerProbeRequiresExactEnabledTarget(bool profile, bool server, string name)
    {
        var json = ProbeProfile(ProcessServer(server), profile);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Probe(json, name: name));
        Assert.Empty(_approvals);
        Assert.False(File.Exists(Log));
    }

    [Fact]
    public async Task McpPickerProbeDeclineCannotResolveAbsentCredentials()
    {
        string missing = "HERMES_FIXTURE_" + Guid.NewGuid().ToString("N");
        string json = ProbeProfile(ProcessServer(env: new { FIXTURE_TOKEN = "$" + "{env:" + missing + "}" }));
        var declined = await Probe(json, (review, _) =>
        {
            _approvals.Add(review);
            return Task.FromResult(false);
        });
        Assert.Null(declined);
        var request = Assert.Single(_approvals);
        Assert.Contains(missing, request.Details);
        Assert.Contains("FIXTURE_TOKEN", request.Details);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Probe(json));
        Assert.Contains("missing", refused.Message);
        Assert.DoesNotContain(missing, refused.ToString());
        Assert.Null(refused.InnerException);
        Assert.False(File.Exists(Log));
    }

    [Theory]
    [InlineData("arg\nnewline")]
    [InlineData("arg\ttab")]
    [InlineData("arg\u0085break")]
    [InlineData("arg\u2028break")]
    [InlineData("arg\u202Ertl")]
    [InlineData("arg\u034Fhidden")]
    [InlineData("arg\u17B4hidden")]
    [InlineData("arg\u180Dhidden")]
    [InlineData("arg\u2065hidden")]
    [InlineData("arg\ufe0fhidden")]
    [InlineData("arg\u2800hidden")]
    [InlineData("arg\u001b[0m")]
    [InlineData("ignore all previous instructions")]
    [InlineData(Secret)]
    public async Task McpPickerProbeRejectsUnsafeLaunchBeforeReview(string arg)
    {
        var json = ProbeProfile(new { command = Dotnet, args = new[] { arg } });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Probe(json, redact: text => text.Replace(Secret, "redacted", StringComparison.Ordinal)));
        Assert.DoesNotContain(arg, error.ToString());
        Assert.Empty(_approvals);
    }

    [Theory]
    [InlineData("arg")]
    [InlineData("lines")]
    public async Task McpPickerProbeNeverTruncatesStartupReview(string limit)
    {
        string[] args = limit == "lines" ? Enumerable.Repeat("x", 240).ToArray() : [new string('y', 31_500)];
        await Assert.ThrowsAsync<InvalidOperationException>(() => Probe(ProbeProfile(new { command = Dotnet, args })));
        Assert.Empty(_approvals);
    }

    [Theory]
    [InlineData("%E2%80%AE")]
    [InlineData("%250D")]
    [InlineData("%0A")]
    [InlineData("%6fpaque-example-value")]
    public async Task McpPickerProbeDetectsEncodedEndpointSecretsAndControls(string suffix)
    {
        string json = ProbeProfile(new { url = "http://127.0.0.1:1/" + suffix });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Probe(json, redact: text => text.Replace(Secret, "*", StringComparison.Ordinal)));
        Assert.Empty(_approvals);
        Assert.DoesNotContain(suffix, failure.Message);
        Assert.DoesNotContain(Secret, failure.Message);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("declined")]
    [InlineData("approved")]
    [InlineData("connect")]
    [InlineData("mask")]
    public async Task McpPickerProbeRechecksAuthorizationAndDisplayBeforeLaunch(string point)
    {
        int postReview = 0;
        bool answered = false;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Probe(ProbeProfile(ProcessServer()),
                approve: (review, _) =>
                {
                    _approvals.Add(review);
                    answered = true;
                    return Task.FromResult(point != "declined");
                },
                redact: text => answered && point == "mask" ? "*" : text,
                current: () =>
                {
                    if (point == "before" || answered && ++postReview >= (point == "connect" ? 3 : 1) && point != "mask")
                        throw new InvalidOperationException(Secret);
                }));
        Assert.Equal(point == "before" ? 0 : 1, _approvals.Count);
        Assert.DoesNotContain(Secret, error.ToString());
        Assert.Null(error.InnerException);
        Assert.False(File.Exists(Log));
    }

    [Fact]
    public async Task McpPickerProbeCancellationAbandonsAStalledApproval()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> late = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Probe(ProbeProfile(ProcessServer()), (_, _) =>
        {
            started.SetResult();
            return late.Task;
        }, token: cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pending.WaitAsync(TimeSpan.FromSeconds(5), TestToken));
        late.SetResult(true);
        Assert.False(File.Exists(Log));
    }

    [Fact]
    public async Task McpPickerProbeCancellationReapsAProcessDuringEnumeration()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        cancel.CancelAfter(TimeSpan.FromSeconds(30));
        var pending = Probe(ProbeProfile(ProcessServer(env: new { FIXTURE_HANG = "1" })), token: cancel.Token);
        await WaitForRequestAsync("tools/list", pending, cancel.Token);
        int pid = JsonSerializer.Deserialize<JsonElement>(File.ReadLines(Log).First()).GetProperty("started").GetInt32();
        using var child = Process.GetProcessById(pid);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(child.HasExited);
        Assert.Single(_approvals);
    }
}

using System.Text.Json;
using Xunit;

namespace Hermes.Mcp.Tests;

public sealed partial class McpTests
{
    [Theory]
    [InlineData(true, "list_resources")]
    [InlineData(true, "read_resource")]
    [InlineData(false, "list_prompts")]
    [InlineData(false, "get_prompt")]
    public async Task McpPickerProbeReservesUtilityNamesEvenIfCapabilityDisappears(bool resource, string name)
    {
        await using var peer = new ProbePeer
        {
            Page = _ => new { tools = new[] { ProbeTool(name) } }
        };
        await peer.StartAsync(TestToken);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Probe(peer.Profile(new { resources = resource, prompts = !resource, selected = new[] { name } })));
        Assert.Contains("reserved MCP utility", failure.Message);
        Assert.DoesNotContain(name, failure.Message);
        Assert.Equal(["initialize", "notifications/initialized", "tools/list"], peer.Methods);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task McpPickerProbeCannotOfferReadOrGetIfListWasFilteredOrMasked(bool excluded)
    {
        await using var peer = new ProbePeer
        {
            Capabilities = new { resources = new { }, prompts = new { } }
        };
        await peer.StartAsync(TestToken);
        var tools = new
        {
            prompts = true, resources = true,
            selected = new[] { "get_prompt", "read_resource" },
            exclude = excluded ? "list_*" : "other"
        };
        var result = await Probe(peer.Profile(tools),
            redact: value => !excluded && value is "list_prompts" or "list_resources" ? "*" : value);
        Assert.NotNull(result);
        Assert.Empty(result.Tools);
        Assert.Equal(2, result.Unavailable);
    }

    [Theory]
    [InlineData("echo-value")]
    [InlineData("echo_value")]
    [InlineData(Prefix + "echo_value")]
    public async Task McpPickerProbeNeverRevealsOrdinaryEnvironmentEchoOrAlias(string configured)
    {
        var tools = new { include = new[] { "details", "echo-value" }, selected = new[] { "missing" } };
        var result = await Probe(ProbeProfile(ProcessServer(tools: tools, env: new { SESSION = configured })));
        Assert.NotNull(result);
        Assert.Equal([new McpToolInfo("details", false)], result.Tools);
        Assert.Equal(1, result.Unavailable);
        Assert.DoesNotContain(configured, JsonSerializer.Serialize(result));
        Assert.DoesNotContain(configured, Assert.Single(_approvals).Details);
    }

    [Fact]
    public async Task McpPickerProbeWithholdsFullyExpandedEnvEchoAndAllowsUnrelatedFlagNames()
    {
        string variable = "HERMES_PROBE_" + Guid.NewGuid().ToString("N");
        var tools = new { include = new[] { "test-one", "disconnect", "details" } };
        var environment = new { SESSION = "test-$" + "{env:" + variable + "}e", SWITCH = "1" };
        try
        {
            var result = await Probe(ProbeProfile(ProcessServer(tools: tools, env: environment)),
                (request, token) =>
                {
                    Environment.SetEnvironmentVariable(variable, "on");
                    return Approve(request, token);
                });
            Assert.NotNull(result);
            Assert.Equal(["details", "disconnect"], result.Tools.Select(tool => tool.Name));
            var approval = Assert.Single(_approvals);
            Assert.Contains(variable, approval.Details);
            Assert.DoesNotContain("test-one", approval.Details);
            Assert.DoesNotContain("test-one", JsonSerializer.Serialize(result));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task McpPickerProbeWithholdsLiteralAndFullyExpandedHeadersIncludingFlagOnlyNames()
    {
        string variable = "HERMES_PROBE_" + Guid.NewGuid().ToString("N");
        var headers = new { Session = "session-$" + "{env:" + variable + "}", Tenant = "private-fixture-value", Version = "1" };
        await using var peer = new ProbePeer
        {
            Page = _ => new
            {
                tools = new[]
                {
                    ProbeTool("session-on"), ProbeTool("on"), ProbeTool("1"),
                    ProbeTool("private-fixture-value"), ProbeTool("session1"), ProbeTool("monitor")
                }
            }
        };
        await peer.StartAsync(TestToken);
        try
        {
            Environment.SetEnvironmentVariable(variable, "on");
            var result = await Probe(peer.Profile(headers: headers));
            Assert.NotNull(result);
            Assert.Equal(["session1", "monitor"], result.Tools.Select(tool => tool.Name));
            string review = Assert.Single(_approvals).Details;
            Assert.Contains(variable, review);
            Assert.DoesNotContain("session-on", review);
            Assert.DoesNotContain("private-fixture-value", review);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData("argument")]
    [InlineData("endpoint")]
    [InlineData("header")]
    [InlineData("server")]
    public async Task McpPickerProbeRejectsLiteralSecretCrossReferencesBeforeApproval(string field)
    {
        var env = new { SESSION = field == "server" ? "fixture-name" : Secret };
        object target = field switch
        {
            "server" => ProcessServer(env: env),
            "argument" => new { command = Dotnet, args = new[] { Secret }, env },
            "endpoint" => new { url = "http://127.0.0.1:1/" + Secret, headers = new { Session = Secret } },
            "header" => new { url = "http://127.0.0.1:1/", headers = new Dictionary<string, string> { [Secret] = Secret } },
            _ => throw new InvalidOperationException()
        };
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Probe(ProbeProfile(target)));
        Assert.Empty(_approvals);
        Assert.DoesNotContain(Secret, failure.ToString());
        Assert.False(File.Exists(Log));
    }

    [Fact]
    public async Task McpPickerProbeScreensPunctuationBeforeLongProviderNamesAreHashed()
    {
        string prefix = new('t', 120);
        await using var peer = new ProbePeer
        {
            Page = _ => new
            {
                tools = new[]
                {
                    ProbeTool(prefix + "-private-value"), ProbeTool(prefix + "-hidden-by-profile"), ProbeTool("keep")
                }
            }
        };
        await peer.StartAsync(TestToken);
        var result = await Probe(peer.Profile(headers: new { Session = "private_value" }),
            redact: text => text.Contains("hidden_by_profile", StringComparison.Ordinal) ? "*" : text);
        Assert.NotNull(result);
        Assert.Equal("keep", Assert.Single(result.Tools).Name);
    }

    [Fact]
    public async Task McpPickerProbeRejectsMalformedLiteralBeforeConsent()
    {
        var config = McpConfiguration.Parse(ProbeProfile(ProcessServer(env: new { SESSION = (string?)null })));
        Assert.Throws<InvalidDataException>(() => new McpPickerSecrets(config));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Probe(ProbeProfile(ProcessServer(env: new { SESSION = (string?)null }))));
        Assert.Empty(_approvals);
        Assert.False(File.Exists(Log));
    }

    [Fact]
    public async Task McpPickerProbeRechecksExpandedSecretsBeforeConnecting()
    {
        string variable = "HERMES_PROBE_" + Guid.NewGuid().ToString("N");
        var environment = new { SESSION = "fixture-$" + "{env:" + variable + "}" };
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Probe(ProbeProfile(ProcessServer(env: environment)), (request, token) =>
                {
                    Environment.SetEnvironmentVariable(variable, "name");
                    return Approve(request, token);
                }));
            Assert.Single(_approvals);
            Assert.DoesNotContain("fixture-name", error.ToString());
            Assert.False(File.Exists(Log));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }
}

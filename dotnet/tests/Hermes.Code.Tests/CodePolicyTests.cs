using System.Text.Json;
using Hermes.Core;

namespace Hermes.Code.Tests;

public sealed class CodePolicyTests : CodeFixture
{
    private CodeOptions Config => new(Path.Join(Root, OperatingSystem.IsWindows() ? "python.exe" : "python"));

    [Fact]
    public void ConfigurationRequiresAnAbsoluteInterpreterAndBoundedLimits()
    {
        Config.Validate();
        Assert.Throws<ArgumentException>(() => new CodeOptions("python3").Validate());
        Assert.Throws<ArgumentException>(() => (Config with { TimeoutSeconds = 0 }).Validate());
        Assert.Throws<ArgumentException>(() => (Config with { TimeoutSeconds = 601 }).Validate());
        Assert.Throws<ArgumentException>(() => (Config with { MaxToolCalls = -1 }).Validate());
        Assert.Throws<ArgumentException>(() => (Config with { MaxToolCalls = 51 }).Validate());
        Assert.Throws<ArgumentException>(() => (Config with { Interpreter = Config.Interpreter + "\n" }).Validate());
        (Config with { MaxToolCalls = 0 }).Validate();
        Assert.Equal(300, Config.TimeoutSeconds);
        Assert.Equal(50, Config.MaxToolCalls);
    }

    [Fact]
    public void DefinitionShowsOnlyEnabledUpstreamCallbacksAndNoEnvironmentControls()
    {
        var enabled = new[] { Tool("read_file"), Tool("process_manage"), Tool("memory"), Tool("execute_code"), Tool("web_extract") };
        var definition = CodeTool.Definition(Config, enabled);
        Assert.Equal("execute_code", definition.Name);
        Assert.Contains("read_file(", definition.Description);
        Assert.Contains("web_extract(", definition.Description);
        foreach (var unavailable in new[] { "terminal", "memory", "process_manage", "execute_code", "web_search", "write_file", "patch" })
            Assert.DoesNotContain(unavailable, definition.Description);
        var schema = JsonSerializer.Deserialize<JsonElement>(definition.ParametersJson);
        Assert.Equal(["code", "reset"], schema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        var noCallbacks = CodeTool.Definition(Config with { MaxToolCalls = 0 }, enabled);
        Assert.Contains("No tool callbacks", noCallbacks.Description);
        Assert.DoesNotContain("read_file", noCallbacks.Description);
        Assert.Equal(["web_search", "web_extract", "read_file", "write_file", "search_files", "patch", "terminal"],
            CodeRpc.Signatures.Keys);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"code":"x","code":"y"}""")]
    [InlineData("""{"code":"a","interpreter":"python3"}""")]
    [InlineData("""{"code":"a","enabled_tools":["memory"]}""")]
    [InlineData("""{"code":"a","timeout":50}""")]
    [InlineData("""{"code":"a","reset":"true"}""")]
    [InlineData("""{"code":"a\u001b[0m"}""")]
    [InlineData("""{"code":"a\u202eb"}""")]
    [InlineData("""{"code":"a\rb"}""")]
    public async Task ExtraFieldsDuplicateValuesAndHiddenSourceAreNotApproved(string args)
    {
        var approvals = 0;
        var result = await CodeTool.ExecuteAsync(Config, Home, Project, new ToolCall("id", "execute_code", args),
            [], (_, _) => throw new InvalidOperationException(), (_, _) =>
            {
                approvals++;
                return Task.FromResult(true);
            }, cancellationToken: Token);
        Assert.True(result.IsError);
        Assert.Equal(0, approvals);
        Assert.Empty(Directory.GetFileSystemEntries(Project));
    }

    [Fact]
    public async Task DenialDoesNotDispatchOrLaunchEvenWithValidCode()
    {
        var approvals = 0;
        var calls = 0;
        var marker = Path.Join(Project, "unexpected.md");
        var code = $"from pathlib import Path\nPath({JsonSerializer.Serialize(marker)}).touch()";
        var config = PythonAvailable ? Options : Config;
        foreach (var decision in new ApprovalHandler?[] { null, (_, _) =>
        {
            approvals++;
            return Task.FromResult(false);
        } })
        {
            var result = await CodeTool.ExecuteAsync(config, Home, Project, Command(code), [Tool("read_file")], (_, _) =>
            {
                calls++;
                return Task.FromResult(new ToolResult("{}"));
            }, decision, cancellationToken: Token);
            Assert.True(result.IsError);
        }
        Assert.Equal(PythonAvailable ? 1 : 0, approvals);
        Assert.Equal(0, calls);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task InterpreterOrWorkspaceChangesDuringApprovalPreventLaunch()
    {
        if (OperatingSystem.IsWindows()) return;
        var marker = Path.Join(Project, "unexpected.md");
        var proposed = Config;
        await File.WriteAllTextAsync(proposed.Interpreter, $"#!/bin/sh\nprintf ran > '{marker}'\n", Token);
        File.SetUnixFileMode(proposed.Interpreter, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var result = await Run("print(2)", proposed, (request, _) =>
        {
            Assert.Contains(proposed.Interpreter, request.Details);
            File.AppendAllText(proposed.Interpreter, "# changed\n");
            return Task.FromResult(true);
        });
        Assert.True(result.IsError);
        Assert.Contains("changed during approval", result.Content);
        Assert.False(File.Exists(marker));
        var projectClient = Path.Join(Project, "interpreter");
        File.Move(proposed.Interpreter, projectClient);
        var approvals = 0;
        var blocked = await Run("print(2)", proposed with { Interpreter = projectClient }, (_, _) =>
        {
            approvals++;
            return Task.FromResult(true);
        });
        Assert.True(blocked.IsError);
        Assert.Equal(0, approvals);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task LargeUtf8CodeIsRejectedBeforeApproval()
    {
        var approvals = 0;
        var result = await Run("#" + new string('é', 33000), approval: (_, _) =>
        {
            approvals++;
            return Task.FromResult(true);
        });
        Assert.True(result.IsError);
        Assert.Contains("64 KiB", result.Content);
        Assert.Equal(0, approvals);
    }
}

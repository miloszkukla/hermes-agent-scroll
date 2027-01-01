using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Code.Tests;

public sealed class BridgeTests : CodeFixture
{
    private const string NeedsPython = "Set HERMES_TEST_PYTHON to a trusted Python 3 interpreter to enable this test.";

    [Fact(SkipUnless = nameof(PythonAvailable), SkipType = typeof(CodeFixture), Skip = NeedsPython)]
    public async Task ConcurrentHelpersKeepEachReplyWithItsOriginalRequest()
    {
        const string source = """
            from concurrent.futures import ThreadPoolExecutor
            from hermes_tools import web_search, web_extract
            def fetch(i):
                return web_search(str(i))["value"]
            with ThreadPoolExecutor(max_workers=4) as pool:
                print(list(pool.map(fetch, range(8))))
            print(web_extract(["https://example.invalid"], char_limit=2000)["value"])
            """;
        var overlap = 0;
        var active = 0;
        var result = Result(await Run(source, enabled: [Tool("web_search"), Tool("web_extract")], dispatch: async (call, token) =>
        {
            if (Interlocked.Increment(ref active) != 1) Interlocked.Increment(ref overlap);
            await Task.Delay(5, token);
            var args = JsonSerializer.Deserialize<JsonElement>(call.Arguments);
            var value = call.Name == "web_search" ? int.Parse(args.GetProperty("query").GetString()!)
                : args.GetProperty("char_limit").GetInt32();
            Interlocked.Decrement(ref active);
            return new ToolResult(JsonSerializer.Serialize(new { value }));
        }));
        Assert.Equal(0, overlap);
        Assert.Equal(9, result.GetProperty("tool_calls_made").GetInt32());
        Assert.Empty(result.GetProperty("tool_errors").EnumerateArray());
        Assert.Equal("[0, 1, 2, 3, 4, 5, 6, 7]\n2000\n", result.GetProperty("output").GetString()!.ReplaceLineEndings("\n"));
    }

    [Fact(SkipUnless = nameof(PythonAvailable), SkipType = typeof(CodeFixture), Skip = NeedsPython)]
    public async Task ASecondCallOverBudgetCannotReachTheHostTool()
    {
        const string source = """
            from hermes_tools import read_file
            print(read_file("one.md")["content"])
            print("error" in read_file("two.md"))
            """;
        var calls = new List<string>();
        var result = Result(await Run(source, Options with { MaxToolCalls = 1 }, enabled: [Tool("read_file")], dispatch: (call, _) =>
        {
            calls.Add(JsonSerializer.Deserialize<JsonElement>(call.Arguments).GetProperty("path").GetString()!);
            return Task.FromResult(new ToolResult("""{"content":"first"}"""));
        }));
        Assert.Equal(["one.md"], calls);
        Assert.Equal("first\nTrue\n", result.GetProperty("output").GetString()!.ReplaceLineEndings("\n"));
        Assert.Equal(1, result.GetProperty("tool_calls_made").GetInt32());
        Assert.Single(result.GetProperty("tool_errors").EnumerateArray());
    }

    [Fact(SkipUnless = nameof(PythonAvailable), SkipType = typeof(CodeFixture), Skip = NeedsPython)]
    public async Task LocalHelpersStillWorkWhenCallbacksAreDisabled()
    {
        const string source = """
            import hermes_tools
            from hermes_tools import json_parse, retry, shell_quote
            print(hasattr(hermes_tools, "read_file"))
            print(json_parse('\ufeff{"n":1}')["n"])
            print(shell_quote("two words"))
            attempts = iter([0, 1])
            print(retry(lambda: 4 // next(attempts), delay=0))
            """;
        var result = Result(await Run(source, Options with { MaxToolCalls = 0 }, enabled: [Tool("read_file")]));
        Assert.Equal("False\n1\n'two words'\n4\n", result.GetProperty("output").GetString()!.ReplaceLineEndings("\n"));
        Assert.Equal(0, result.GetProperty("tool_calls_made").GetInt32());
    }

    [Fact(SkipUnless = nameof(PythonAvailable), SkipType = typeof(CodeFixture), Skip = NeedsPython)]
    public async Task AnExistingFileStillNeedsAReadReceiptBeforeOverwrite()
    {
        var path = Path.Join(Project, "sample.md");
        await File.WriteAllTextAsync(path, "initial", Token);
        var approvals = 0;
        await using var tools = new WorkspaceTools(Home, Project, (_, _) =>
        {
            approvals++;
            return Task.FromResult(true);
        });
        var result = Result(await Run("from hermes_tools import write_file\nprint('error' in write_file('sample.md','new'))",
            enabled: tools.Definitions, dispatch: tools.ExecuteAsync));
        Assert.Equal("True", result.GetProperty("output").GetString()!.Trim());
        Assert.Equal(0, approvals);
        Assert.Single(result.GetProperty("tool_errors").EnumerateArray());
        Assert.Equal("initial", await File.ReadAllTextAsync(path, Token));
        Assert.Empty(tools.Checkpoints);
    }

    [Fact(SkipUnless = nameof(PythonAvailable), SkipType = typeof(CodeFixture), Skip = NeedsPython)]
    public async Task OutputAndDiagnosticsRemainBoundedAroundMultiChunkCallbacks()
    {
        const string source = """
            import sys
            from hermes_tools import read_file
            sys.stderr.write("head:\x1eordinary" + "e" * 25000)
            response = read_file("r" * 32000)
            sys.stderr.write("last-error")
            print("start-" + "a" * 100000 + response["content"])
            """;
        var result = Result(await Run(source, enabled: [Tool("read_file")], dispatch: (call, _) =>
        {
            var path = JsonSerializer.Deserialize<JsonElement>(call.Arguments).GetProperty("path").GetString()!;
            return Task.FromResult(new ToolResult(JsonSerializer.Serialize(new { content = $"-end-{path.Length}" })));
        }));
        Assert.True(result.GetProperty("stdout_truncated").GetBoolean());
        Assert.True(result.GetProperty("stderr_truncated").GetBoolean());
        Assert.Equal(50_000, result.GetProperty("stdout_bytes_captured").GetInt32());
        Assert.True(result.GetProperty("stdout_bytes_omitted").GetInt32() > 50_000);
        var output = result.GetProperty("output").GetString()!;
        Assert.StartsWith("start-", output);
        Assert.EndsWith("-end-32000", output.TrimEnd());
        Assert.Contains("output truncated", output);
        Assert.InRange(Encoding.UTF8.GetByteCount(output), 50_000, 50_050);
        var stderr = result.GetProperty("stderr").GetString()!;
        Assert.StartsWith("head:ordinary", stderr);
        Assert.EndsWith("last-error", stderr);
        Assert.DoesNotContain("read_file", stderr);
        Assert.InRange(Encoding.UTF8.GetByteCount(stderr), 10_000, 10_050);
        Assert.Equal(25_024, result.GetProperty("stderr_bytes_total").GetInt32());
    }
}

using System.Text;
using System.Text.Json;

namespace Hermes.Mcp.Tests;

public sealed class McpPickerPolicyTests
{
    private static string Profile(string tools = "{}", bool enabled = true) =>
        "{\"enabled\":true,\"mcp_servers\":{\"demo\":{\"command\":\"never-run\",\"enabled\":" +
        (enabled ? "true" : "false") + ",\"tools\":" + tools + "}}}";

    private static ToolFilter ParseTools(string tools) => McpConfiguration.Parse(Profile(tools)).McpServers["demo"].Tools;

    [Fact]
    public void LiteralValuesAreNeverAcceptedAsAliasesOrSelectionsAcrossServers()
    {
        const string json = """
            {"enabled":true,"mcp_servers":{
                "one":{"command":"fixture","env":{"SESSION":"private-fixture-value"}},
                "two":{"command":"fixture2","tools":{}}
            }}
            """;
        const string secret = "private-fixture-value";
        var error = Assert.Throws<InvalidDataException>(() =>
            McpPickerPolicy.Inspect(json.Replace("\"two\"", $"\"{secret}\"")));
        Assert.DoesNotContain(secret, error.ToString());
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(json, "two", [secret]));
        var ambiguous = json.Replace(secret, "private_fixture_value");
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(ambiguous, "two", [secret]));
        var flag = json.Replace(secret, "1");
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(flag, "two", ["1"]));
        Assert.Contains("tool1", McpPickerPolicy.SelectTools(flag, "two", ["tool1"]));
    }

    [Fact]
    public void OfflineInventoryIsOrderedAndOnlyIncludesPolicyMetadata()
    {
        const string json = """
            {
              "mcp_servers": {
                "remote": {
                  "url": "https://private.example.invalid/hidden",
                  "headers": { "Authorization": "Bearer ${MCP_TEST_UNSET}" },
                  "tools": { "prompts": true, "selected": [] }
                },
                "alpha": {
                  "command": "private-executable", "args": ["private-argument"], "enabled": false,
                  "env": { "VAR": "${env:MCP_TEST_UNSET}" }, "tools": { "resources": true }
                },
                "beta": { "command": "never-run", "tools": { "selected": ["run"] } }
              }
            }
            """;
        var overview = McpPickerPolicy.Inspect(json);
        Assert.False(overview.Enabled);
        Assert.Equal([
            new McpServerInfo("alpha", true, false, null, true, false),
            new McpServerInfo("beta", true, true, 1, false, false),
            new McpServerInfo("remote", false, true, 0, false, true)
        ], overview.Servers);
        var display = JsonSerializer.Serialize(overview);
        Assert.DoesNotContain("private", display);
        Assert.DoesNotContain("MCP_TEST", display);
        Assert.DoesNotContain("Authorization", display);
        Assert.Empty(McpPickerPolicy.Inspect("{}").Servers);
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SetEnabled(json, "alpha", true));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(json, "beta", []));
    }

    [Fact]
    public void RuntimeSelectionIsOrdinalAndOnlyNarrowsExistingFilters()
    {
        const string tools = """
            {
              "include": ["read-*","list_resources","read_resource","list_prompts","get_prompt"],
              "exclude": "read-private*",
              "selected": ["read-item","read-private-1","write","list_resources","list_prompts"]
            }
            """;
        var filter = ParseTools(tools);
        var allowed = filter.Compile();
        Assert.True(allowed("read-item"));
        Assert.True(allowed("list_resources"));
        Assert.True(allowed("list_prompts"));
        Assert.False(allowed("read-Item"));
        Assert.False(allowed("read-private-1"));
        Assert.False(allowed("write"));
        Assert.False(allowed("read-new"));
        Assert.False(allowed("read_resource"));
        Assert.False(allowed("get_prompt"));
        var probe = filter.Compile(ignoreSelection: true);
        Assert.True(probe("read-new"));
        Assert.True(probe("read_resource"));
        Assert.False(probe("read-private-1"));
        Assert.False(probe("write"));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(Profile(tools), "demo", ["write"]));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(Profile(tools), "demo", ["read-private-1"]));
        var selected = McpPickerPolicy.SelectTools(Profile(tools), "demo", ["read-new"]);
        var after = McpConfiguration.Parse(selected).McpServers["demo"].Tools.Compile();
        Assert.True(after("read-new"));
        Assert.False(after("read-item"));
    }

    [Fact]
    public void AbsentAndEmptyMasksAreDistinct()
    {
        var original = ParseTools("{}");
        Assert.Null(McpPickerPolicy.Mask(original));
        Assert.True(original.Compile()("any-name"));
        var empty = ParseTools("""{"selected":[]}""");
        Assert.Empty(McpPickerPolicy.Mask(empty)!);
        Assert.False(empty.Compile()("any-name"));
        Assert.True(empty.Compile(ignoreSelection: true)("any-name"));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.Mask(null!));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("\"single\"")]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("[42]")]
    [InlineData("[[]]")]
    [InlineData("[{}]")]
    [InlineData("[\"\\ud800\"]")]
    [InlineData("[\"same\",\"s\\u0061me\"]")]
    [InlineData("[\"a/b\",\"a.b\"]")]
    [InlineData("[\"a_b\",\"a-b\"]")]
    public void MalformedMasksNeverBecomeUnrestrictedEvenDuringDiscovery(string mask)
    {
        var tools = "{\"selected\":" + mask + "}";
        Assert.Throws<InvalidDataException>(() => ParseTools(tools).Compile());
        Assert.Throws<InvalidDataException>(() => ParseTools(tools).Compile(ignoreSelection: true));
        Assert.Throws<InvalidDataException>(() => McpSession.ValidateConfiguration(Profile(tools, false)));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.Inspect(Profile(tools, false)));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(Profile(tools), "demo", []));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("x y")]
    [InlineData("echo?")]
    [InlineData("echo*")]
    [InlineData("echo[0]")]
    [InlineData("foo\\bar")]
    [InlineData("fóo")]
    [InlineData("hidden\u200btext")]
    [InlineData("hidden\u001bcontrol")]
    [InlineData("sk-fixturesyntheticvalue123456")]
    public void UnsafeIdentifiersFailClosedWithoutEchoingTheInput(string name)
    {
        Assert.False(McpPickerPolicy.SafeName(name));
        var error = Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(Profile(), "demo", [name]));
        if (name.Length > 3)
            Assert.DoesNotContain(name, error.ToString());
        var json = JsonSerializer.Serialize(new { mcp_servers = new Dictionary<string, object> { [name] = new { command = "ignored" } } });
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.Inspect(json));
        var mask = JsonSerializer.Serialize(new { selected = new[] { name } });
        Assert.Throws<InvalidDataException>(() => ParseTools(mask).Compile());
    }

    [Fact]
    public void NonAsciiNamesRemainUsableInOlderUnmaskedRuntimeProfiles()
    {
        const string json = """{"mcp_servers":{"日本語":{"command":"fixture","tools":{"include":"ą*"}}}}""";
        McpSession.ValidateConfiguration(json);
        Assert.True(McpConfiguration.Parse(json).McpServers["日本語"].Tools.Compile()("ąbc"));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.Inspect(json));
    }

    [Fact]
    public void NameAndSelectionLimitsAreInclusive()
    {
        string[] names = [new string('A', 256), "a0", ..Enumerable.Range(0, 94).Select(i => "A" + i)];
        var json = McpPickerPolicy.SelectTools(Profile(), "demo", names);
        var filter = McpConfiguration.Parse(json).McpServers["demo"].Tools;
        Assert.Equal(96, McpPickerPolicy.Mask(filter)!.Count);
        Assert.True(filter.Compile()(names[0]));
        Assert.True(filter.Compile()("a0"));
        Assert.True(filter.Compile()("A0"));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(Profile(), "demo", [..names, "excess"]));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(Profile(), "demo", [new string('A', 257)]));
        var tooMany = JsonSerializer.Serialize(new { selected = names.Append("excess") });
        Assert.Throws<InvalidDataException>(() => ParseTools(tooMany).Compile());
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(Profile(), "demo", ["a", "a"]));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(Profile(), "demo", ["a-b", "a_b"]));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(Profile(), "demo", [null!]));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(Profile(), "demo", null!));
    }

    [Fact]
    public void ReplacementsTouchOnlyTheExactDecodedTargetValue()
    {
        const string json = """
            {
              "enabled" : true,
              "mcp_\u0073ervers" : {
                "demo" : { "enabled":true, "command":"never-run", "tools":{"selected":["duplicate"]} },
                "de\u006Do/2" : {
                  "en\u0061bled" :  true ,
                  "command" : "never-run",
                  "args": ["țест 🌐","\"selected\":[\"duplicate\"]"],
                  "env" : { "enabled": "true", "FAKE" : "${env:UNKNOWN}" },
                  "to\u006fls" : {
                    "include" : "e*", "ex\u0063lude" : ["evil*"],
                    "s\u0065lected" :   [ "echo", "egs" ] ,
                    "prompts" : true
                  }
                }
              }
            }
            """;
        var original = json.Replace("\n", "\r\n");
        var updated = McpPickerPolicy.SelectTools(original, "demo/2", ["echo-2", "entries/v1.a_b"]);
        Assert.Equal(original.Replace("[ \"echo\", \"egs\" ]", "[\"echo-2\",\"entries/v1.a_b\"]"), updated);
        var disabled = McpPickerPolicy.SetEnabled(updated, "demo/2", false);
        Assert.Equal(updated.Replace(":  true ,", ":  false ,"), disabled);
        Assert.Equal(updated, McpPickerPolicy.SetEnabled(disabled, "demo/2", true));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(disabled, "demo/2", []));
    }

    [Theory]
    [InlineData("", ",\"tools\":{\"selected\":[]}")]
    [InlineData(",\"tools\":{  }", ",\"tools\":{\"selected\":[]  }")]
    [InlineData(",\"tools\":{\"include\":\"*\" }", ",\"tools\":{\"include\":\"*\",\"selected\":[] }")]
    public void MissingFieldsAreAppendedWithoutReserializingTheObject(string before, string after)
    {
        const string prefix = " \t{\"enabled\":true,\"mcp_servers\":{\"demo\":{\"command\":\"never-run\"";
        const string suffix = " \n} } }\r\n";
        var json = prefix + before + suffix;
        Assert.Equal(prefix + after + suffix, McpPickerPolicy.SelectTools(json, "demo", []));
        Assert.Equal(prefix + before + ",\"enabled\":false" + suffix, McpPickerPolicy.SetEnabled(json, "demo", false));
    }

    [Theory]
    [InlineData("Demo")]
    [InlineData("dem")]
    [InlineData("demo ")]
    [InlineData("demo2")]
    public void ServerSelectionIsExactAndOrdinal(string name)
    {
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SetEnabled(Profile(), name, false));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(Profile(), name, []));
    }

    [Theory]
    [InlineData("a-b", "a.b")]
    [InlineData("x/y", "x_y")]
    [InlineData("a", "a__b")]
    [InlineData("a--b", "a")]
    [InlineData("a", "a_")]
    public void OverlappingWirePrefixesAreBlockedEvenIfOneServerIsDisabled(string first, string second)
    {
        var servers = new Dictionary<string, object>
        {
            [first] = new { command = "ignored" }, [second] = new { command = "ignored", enabled = false }
        };
        var json = JsonSerializer.Serialize(new { enabled = true, mcp_servers = servers });
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.Inspect(json));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SetEnabled(json, second, true));
    }

    [Theory]
    [InlineData("""{"enabled":true,"\u0065nabled":false}""")]
    [InlineData("""{"mcp_servers":{"a":{"command":"abc"},"\u0061":{"command":"xyz"}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"command":"abc","env":{"VAR":"val","V\u0041R":"val"}}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"command":"abc","\u0063ommand":"xyz"}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"command":"abc","tools":{"selected":[],"se\u006cected":["echo"]}}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"command":"abc","tools":null}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"enabled":false,"command":"bad/path"}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"enabled":false,"url":"https://example.invalid","headers":{"X":"${?}"}}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"enabled":false,"command":"abc","tools":{"exclude":[42]}}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"enabled":false,"command":"abc","tools":{"include":"\ud800"}}}}""")]
    [InlineData("""{"mcp_servers":{"a":{"command":"abc","tools":{"unexpected":true}}}}""")]
    [InlineData("""{"mcp_servers":null}""")]
    [InlineData("""{"enabled":true,}""")]
    [InlineData("""{"unsafe-private-value":"private-value"}""")]
    [InlineData("""{} {}""")]
    [InlineData("")]
    public void InvalidInputAndDuplicateDecodedKeysAreNeverPatched(string json)
    {
        var error = Assert.Throws<InvalidDataException>(() => McpPickerPolicy.Inspect(json));
        Assert.DoesNotContain("private-value", error.ToString());
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SetEnabled(json, "a", true));
    }

    [Fact]
    public void Utf8ByteBoundsApplyBeforeAndAfterEditing()
    {
        var json = Profile().Replace("\"never-run\"", "\"never-run\",\"args\":[\"🌐\"]");
        json += new string(' ', 262_144 - Encoding.UTF8.GetByteCount(json));
        Assert.True(McpPickerPolicy.Inspect(json).Enabled);
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.Inspect(json + " "));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SetEnabled(json, "demo", false));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.SelectTools(json, "demo", []));
        Assert.Throws<InvalidDataException>(() => McpPickerPolicy.Inspect(Profile().Replace("never-run", "\ud800")));
    }
}

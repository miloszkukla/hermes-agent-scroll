using System.Text.Json;

namespace Hermes.Application.Tests;

public sealed class DelegatedTaskTests
{
    private static IReadOnlyList<DelegatedTask> Read(string json, int limit = 2, params string[] secrets) =>
        DelegatedTasks.Parse(JsonElement.Parse(json), limit, secrets);

    [Fact]
    public void DefinitionShowsTheProfileLimitAndOnlySafeToolNames()
    {
        var definition = DelegatedTasks.Definition(2);
        Assert.Equal("delegate_task", definition.Name);
        var schema = JsonElement.Parse(definition.ParametersJson);
        var tasks = schema.GetProperty("properties").GetProperty("tasks");
        Assert.Equal(2, tasks.GetProperty("maxItems").GetInt32());
        var item = tasks.GetProperty("items");
        Assert.False(item.GetProperty("additionalProperties").GetBoolean());
        var choices = item.GetProperty("properties").GetProperty("tools").GetProperty("items").GetProperty("enum");
        Assert.Equal(["read_file", "search_files", "todo_list"], choices.EnumerateArray().Select(tool => tool.GetString()));
        Assert.DoesNotContain("terminal", definition.ParametersJson);
        Assert.DoesNotContain("provider", definition.ParametersJson);
    }

    [Theory]
    [InlineData("""{"goal":"Inspect","context":"README"}""")]
    [InlineData("""{"action":"spawn","role":"leaf","goal":"Inspect","context":"README","tasks":[]}""")]
    [InlineData("""{"goal":"Inspect","context":"README","tasks":"[]","background":false}""")]
    [InlineData("""{"tasks":[{"goal":" Inspect ","context":"README","role":"leaf"}]}""")]
    [InlineData("""{"tasks":"[{\"goal\":\"Inspect\",\"context\":\"README\"}]"}""")]
    public void CanonicalAndLegacyFormsYieldTheSameIndependentTask(string input)
    {
        var task = Assert.Single(Read(input));
        Assert.Equal(new DelegatedTask("Inspect", "README"), task);
    }

    [Fact]
    public void ShortGoalsAndDuplicateFanOutsAreValid()
    {
        var tasks = Read("""{"tasks":[{"goal":"Inspect A","context":"first"},{"goal":"Inspect A","context":"second"}]}""");
        Assert.Equal(["first", "second"], tasks.Select(task => task.Context));
        Assert.All(tasks, task => Assert.Equal("Inspect A", task.Goal));
        Assert.Equal("Check Vec<T>, <div>, {i} and {a,b}",
            Assert.Single(Read("""{"goal":"Check Vec<T>, <div>, {i} and {a,b}"}""")).Goal);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(8, 9)]
    [InlineData(9, 1)]
    public void BatchCannotExceedConfiguredOrAbsoluteChildCount(int limit, int count)
    {
        var input = JsonSerializer.Serialize(new { tasks = Enumerable.Repeat(new { goal = "Check file" }, count) });
        Assert.Throws<ArgumentException>(() => Read(input, limit));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""null""")]
    [InlineData("""{"tasks":[]}""")]
    [InlineData("""{"tasks":true}""")]
    [InlineData("""{"tasks":"[broken]"}""")]
    [InlineData("""{"tasks":"{\"goal\":\"Inspect\"}"}""")]
    [InlineData("""{"tasks":"[{\"goal\":\"First\",\"goal\":\"Second\"}]"}""")]
    [InlineData("""{"goal":"First","goal":"Second"}""")]
    [InlineData("""{"tasks":[{"goal":"valid"},null]}""")]
    [InlineData("""{"tasks":[{"goal":"valid"},{"context":"missing goal"}]}""")]
    [InlineData("""{"goal":"Top","tasks":[{"goal":"Child"}]}""")]
    [InlineData("""{"context":"Shared","tasks":[{"goal":"Child"}]}""")]
    [InlineData("""{"goal":" \t "}""")]
    [InlineData("""{"goal":"Todo"}""")]
    [InlineData("""{"goal":"task  12"}""")]
    [InlineData("""{"goal":"Inspect <feature-name>"}""")]
    [InlineData("""{"goal":"Check {file path}"}""")]
    [InlineData("""{"goal":"Check \u202econtrol"}""")]
    [InlineData("""{"goal":"Inspect","context":"\u0000"}""")]
    [InlineData("""{"goal":10}""")]
    [InlineData("""{"goal":"Inspect","context":["invalid"]}""")]
    public void InvalidBatchFailsAsAUnit(string input) =>
        Assert.Throws<ArgumentException>(() => Read(input));

    [Theory]
    [InlineData("""{"action":"continue","goal":"Inspect"}""")]
    [InlineData("""{"action":"list","goal":"Inspect"}""")]
    [InlineData("""{"goal":"Inspect","background":true}""")]
    [InlineData("""{"goal":"Inspect","role":"orchestrator"}""")]
    [InlineData("""{"goal":"Inspect","toolsets":["terminal"]}""")]
    [InlineData("""{"goal":"Inspect","tools":["read_file","write_file"]}""")]
    [InlineData("""{"goal":"Inspect","tools":["read_file","read_file"]}""")]
    [InlineData("""{"goal":"Inspect","tools":["READ_FILE"]}""")]
    [InlineData("""{"goal":"Inspect","tools":"read_file"}""")]
    [InlineData("""{"goal":"Inspect","tools":null}""")]
    [InlineData("""{"goal":"Inspect","tools":["read_file "]}""")]
    [InlineData("""{"goal":"Inspect","provider":"private-value"}""")]
    [InlineData("""{"goal":"Inspect","api_key":"private-value"}""")]
    [InlineData("""{"tasks":[{"goal":"First"},{"goal":"Second","tools":["mcp__test__read"]}]}""")]
    [InlineData("""{"tasks":[{"goal":"Inspect","model":"private-value"}]}""")]
    [InlineData("""{"tasks":"[{\"goal\":\"Inspect\",\"role\":\"orchestrator\"}]"}""")]
    [InlineData("""{"tasks":[{"goal":"Inspect","images":["private-value"]}]}""")]
    [InlineData("""{"tasks":[{"goal":"Inspect","output_schema":{}}]}""")]
    [InlineData("""{"tasks":[{"goal":"Inspect","group":"background"}]}""")]
    [InlineData("""{"tools":[],"tasks":[{"goal":"Inspect","tools":["read_file"]}]}""")]
    [InlineData("""{"tools":["todo_list"],"tasks":[{"goal":"Inspect","tools":["read_file"]}]}""")]
    public void UnsupportedAuthorityIsRejectedWithoutEchoingTheRequest(string input)
    {
        var error = Assert.Throws<ArgumentException>(() => Read(input));
        Assert.DoesNotContain("private-value", error.Message);
    }

    [Fact]
    public void ByteLimitsIncludeMultibyteTextAndContextAcrossEncodedTasks()
    {
        var goal = new string('é', 4096);
        var context = new string('c', 24576);
        var first = new { goal, context };
        string Input(string more) => JsonSerializer.Serialize(new { tasks =
            JsonSerializer.Serialize(new[] { first, new { goal, context = context + more } }) });
        Assert.Equal(2, Read(Input("")).Count);
        Assert.Throws<ArgumentException>(() => Read(Input("x")));
        Assert.Throws<ArgumentException>(() => Read(JsonSerializer.Serialize(new { goal = goal + "!" })));
        Assert.Throws<ArgumentException>(() => Read(JsonSerializer.Serialize(new { goal, context = new string('x', 32769) })));
        Assert.Throws<ArgumentException>(() => Read(JsonSerializer.Serialize(new { tasks = new string(' ', 524289) + "[]" })));
    }

    [Fact]
    public void ChildPromptsRedactDecodedKnownSecretsAndCredentialShapes()
    {
        const string key = "test+\"<secret>&fixture";
        var task = new { goal = $"Inspect {key}", context = $"Credential {key}\nAuthorization: Bearer synthetic-value" };
        var input = JsonSerializer.Serialize(new { tasks = JsonSerializer.Serialize(new[] { task }) });
        var parsed = Assert.Single(Read(input, 1, key));
        Assert.Equal("Inspect ***", parsed.Goal);
        Assert.StartsWith("Credential ***", parsed.Context);
        Assert.DoesNotContain("synthetic-value", parsed.Context);
    }
}

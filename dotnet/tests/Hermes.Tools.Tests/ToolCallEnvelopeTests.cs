using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class ToolCallEnvelopeTests
{
    [Theory]
    [InlineData("""{"calls":[{"name":"kanban_list","arguments":{"value":1}}]}""")]
    [InlineData("""{"calls":{"name":"kanban_list","arguments":{"value":1}}}""")]
    [InlineData("""{"calls":"[{\"name\":\"kanban_list\",\"arguments\":{\"value\":1}}]"}""")]
    [InlineData("""{"name":"kanban_list","arguments":"{\"value\":1}"}""")]
    [InlineData("""{"name":"kanban_list","arguments":{"value":1}}""")]
    [InlineData("""{"name":"kanban_list","arguments":{"value":1,"text":"\ud83d\udce6"}}""")]
    public void OneLocalCallPreservesTheProviderIdAndArgumentValues(string envelope)
    {
        Assert.True(ToolCallEnvelope.TryUnwrap(new("original-id", "tool_call", envelope), out var inner));
        Assert.Equal("original-id", inner.Id);
        Assert.Equal("kanban_list", inner.Name);
        Assert.Equal(1, JsonElement.Parse(inner.Arguments).GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData("""{"name":"mcp__test__ping"}""")]
    [InlineData("""{"name":"mcp__test__ping","arguments":null}""")]
    [InlineData("""{"name":"mcp__test__ping","arguments":""}""")]
    [InlineData("""{"name":"mcp__test__ping","arguments":"null"}""")]
    [InlineData("""{"name":"mcp__test__ping","arguments":" \n"}""")]
    public void BlankGatewayArgumentsBecomeAnObjectForSubsequentValidation(string envelope)
    {
        Assert.True(ToolCallEnvelope.TryUnwrap(new("id", "tool_call", envelope), out var inner));
        Assert.Equal("{}", inner.Arguments);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"calls":null}""")]
    [InlineData("""{"calls":[]}""")]
    [InlineData("""{"calls":["name"]}""")]
    [InlineData("""{"calls":"[malformed]"}""")]
    [InlineData("""{"calls":[{"name":"one"},{"name":"two"}]}""")]
    [InlineData("""{"calls":[{"name":"one"}],"name":"two"}""")]
    [InlineData("""{"name":"tool_search"}""")]
    [InlineData("""{"name":"tool_describe"}""")]
    [InlineData("""{"name":"tool_call"}""")]
    [InlineData("""{"name":"nested","arguments":{"a":1,"a":2}}""")]
    [InlineData("""{"name":"nested","arguments":"{\"a\":1,\"a\":2}"}""")]
    [InlineData("""{"name":"nested","arguments":{"value":[{"text":"\udffe"}]}}""")]
    [InlineData("""{"name":"nested","arguments":{"\ud800":"invalid key"}}""")]
    [InlineData("""{"name":"one","name":"two"}""")]
    [InlineData("""{"name":"one","id":"other"}""")]
    [InlineData("""{"name":"one","arguments":{},"extra":"x"}""")]
    [InlineData("""{"name":"one","args":{}}""")]
    [InlineData("""{"name":"one","arguments":"[]"}""")]
    [InlineData("""{"name":"one","arguments":[1]}""")]
    [InlineData("""{"name":"one","arguments":true}""")]
    [InlineData("""{"name":"one","arguments":"{"}""")]
    [InlineData("""{"name":"one\n"}""")]
    [InlineData("""{"name":" one"}""")]
    [InlineData("""{"name":5}""")]
    public void AmbiguousRecursiveOrMalformedRequestsDoNotResolve(string envelope)
    {
        Assert.False(ToolCallEnvelope.TryUnwrap(new("id", "tool_call", envelope), out _));
    }

    [Fact]
    public void OuterToolAndEnvelopeLimitsAreCheckedBeforeDispatch()
    {
        Assert.False(ToolCallEnvelope.TryUnwrap(new("id", "other", """{"name":"hello"}"""), out _));
        Assert.False(ToolCallEnvelope.IsBridgeTarget(new string('t', 129)));
        var raw = "{\"name\":\"fixture\",\"arguments\":{\"text\":\"" + new string('é', 131072) + "\"}}";
        Assert.False(ToolCallEnvelope.TryUnwrap(new("id", "tool_call", raw), out _));
    }
}

namespace Hermes.Storage.Tests;

public sealed class ResponseCopyFilterTests
{
    [Theory]
    [InlineData("<think>private</think>")]
    [InlineData("<think source='>'><REASONING>private</REASONING></think>")]
    [InlineData("<mm:think>private</mm:think>")]
    [InlineData("<思考>private</思考>")]
    [InlineData("<tool_call>private</tool_call>")]
    [InlineData("<Tool_Calls><tool_result>private</tool_result></Tool_Calls>")]
    [InlineData("<TOOLCALL a='>' b=\">\">private</toolcall>")]
    [InlineData("<function_call attr='test'>private</function_call>")]
    [InlineData("<ns:Function_Calls><tool_call>private</tool_call></ns:Function_Calls>")]
    [InlineData("<function name=\"example\">private</function>")]
    [InlineData("<tool_call><reasoning>private</reasoning></tool_call>")]
    [InlineData("<arg_key>key</arg_key><arg_value>private</arg_value>")]
    [InlineData("<｜DSML｜invoke name=\"example\"><｜DSML｜parameter name='p'>private</｜DSML｜parameter></｜DSML｜invoke>")]
    [InlineData("<||DSML|| calls><||DSML||invoke name='tool'>private</||DSML||invoke></||DSML|| calls>")]
    [InlineData("<tool_call/>")]
    [InlineData("</tool_call>")]
    public void FiltersUnquotedThinkingAndLeakedArgumentsWithoutJoiningWords(string block)
    {
        using var store = new SessionStore(":memory:");
        var id = store.Create().Id;
        store.Append(id, new("assistant", "a\n" + block + "\nb"));
        Assert.Equal("a\n\nb", store.ResponseForCopy(id).Text);
    }

    [Theory]
    [InlineData("<think>never closed")]
    [InlineData("<thinking where=\"unfinished")]
    [InlineData("<tool_call>private")]
    [InlineData("<tool_call key=\"unfinished>private")]
    [InlineData("<function name='tool'>private")]
    [InlineData("<|DSML|invoke name='x'>private")]
    [InlineData("\n\n--- Attached Context ---\nprivate")]
    [InlineData("\r\n\r\n--- Attached Context ---\r\nprivate")]
    [InlineData("--- Attached Context ---\nprivate")]
    public void UnterminatedPrivateBlocksAndAttachedPayloadsNeverEscape(string suffix)
    {
        using var store = new SessionStore(":memory:");
        var id = store.Create().Id;
        store.Append(id, new("assistant", "before" + suffix));
        Assert.Equal("before", store.ResponseForCopy(id).Text);
        store.Append(id, new("assistant", suffix));
        Assert.Equal(new CopyResponse(1, "before"), store.ResponseForCopy(id));
    }

    [Theory]
    [InlineData("The \u0060<tool_call>example</tool_call>\u0060 tag")]
    [InlineData("\u0060\u0060\u0060xml\n<tool_call name='example'>literal</tool_call>\n\u0060\u0060\u0060")]
    [InlineData("~~~\n<reasoning>literal</reasoning>\n~~~")]
    [InlineData("Use '<function name=\"x\">sample</function>' or <function>")]
    [InlineData("> <think>literal</think>\r\n> <tool_result>literal</tool_result>")]
    [InlineData("x < y && a > b, <tool_calls_example/>")]
    [InlineData("a <parameter>parameter</parameter> and an <invoke>invoke</invoke>")]
    public void LiteralExamplesArePreserved(string text)
    {
        using var store = new SessionStore(":memory:");
        var id = store.Create().Id;
        store.Append(id, new("assistant", text));
        Assert.Equal(text, store.ResponseForCopy(id).Text);
    }

    [Fact]
    public void ClippedArgumentLinesAreWithheldWithoutDiscardingTheFollowingAnswer()
    {
        using var store = new SessionStore(":memory:");
        var id = store.Create().Id;
        store.Append(id, new("assistant", "file</arg_key>\nexample</arg_value>\nanswer"));
        Assert.Equal("\n\nanswer", store.ResponseForCopy(id).Text);
        store.Append(id, new("assistant", "credential</arg_value>"));
        Assert.Equal(new CopyResponse(1, "\n\nanswer"), store.ResponseForCopy(id));
        Assert.Throws<InvalidOperationException>(() => store.ResponseForCopy(id, 2));
    }

    [Fact]
    public void TheFilterCannotChangeReplayOrLeakPrivateStateIntoAnotherReply()
    {
        using var store = new SessionStore(":memory:");
        var id = store.Create().Id;
        const string visible = "  \r\nanswer 🪶\n";
        string raw = visible + string.Concat(Enumerable.Repeat("<tool_calls>", 33)) + "hidden";
        store.Append(id, new("assistant", raw, Reasoning: "additional hidden information"));
        store.Append(id, new("assistant", "next"));
        Assert.Equal(visible, store.ResponseForCopy(id, 1).Text);
        Assert.Equal("next", store.ResponseForCopy(id).Text);
        Assert.Equal(raw, store.Messages(id)[0].Content);
    }
}

using System.Net;
using System.Text.Json;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("md", false)]
    [InlineData("json", false)]
    [InlineData("html", false)]
    [InlineData("md", true)]
    [InlineData("json", true)]
    [InlineData("html", true)]
    public async Task SaveImportedTranscriptHidesInlineAssistantThinkingBeforeReviewAndPublication(string format, bool redact)
    {
        const string user = "<think>literal user example</think> and <thinking>unfinished user example";
        const string code = "Use `<think>inline example</think>` here.";
        const string quote = "“<thinking>quoted example</thinking>”";
        const string fence = "```xml\n<reasoning>fenced example</reasoning>\n```";
        const string hidden = "PRIVATE_PAYLOAD";
        const string reply = "<THINK>" + hidden + "</THINK>One <thought source='review'>" + hidden + "</thought>answer.";
        string json = JsonSerializer.Serialize(new
        {
            messages = new object[]
            {
                new { role = "user", content = user },
                new { role = "assistant", content = reply, reasoning_content = hidden + "_FIELD" },
                new { role = "assistant", content = code + " " + quote + "\n" + fence + "\n<think>" + hidden + "</think>After." },
                new { role = "assistant", content = "<mm:think>" + hidden + "<思考>" + hidden + "</思考></mm:think>" },
                new { role = "assistant", content = "Still visible. <reasoning> " + hidden },
                new { role = "assistant", content = new[]
                {
                    new { type = "text", text = "<reasoning_scratchpad>" + hidden },
                    new { type = "text", text = hidden + "</reasoning_scratchpad>Later answer." }
                } }
            }
        });
        string id = _host.Store.ImportJson(json).Id;
        Assert.Equal(reply, _host.Store.Messages(id)[1].Content);
        int approvals = 0;
        string? preview = null;
        string? path = await _host.SaveAsync(id, new(format, Redact: redact), (file, _) =>
        {
            approvals++;
            Assert.DoesNotContain(hidden, file.Content);
            Assert.Equal(5, file.MessageCount);
            Assert.False(File.Exists(file.Path));
            preview = file.Content;
            return Task.FromResult(true);
        }, Token);
        Assert.Equal(1, approvals);
        Assert.NotNull(path);
        string published = File.ReadAllText(path);
        Assert.Equal(preview, published);
        Assert.DoesNotContain(hidden, published);
        string text = format switch
        {
            "html" => WebUtility.HtmlDecode(published),
            "json" => string.Join("\n", JsonElement.Parse(published).GetProperty("messages").EnumerateArray()
                .Select(message => message.GetProperty("content").GetString())),
            _ => published
        };
        Assert.DoesNotContain(hidden, text);
        foreach (string visible in new[] { user, "One answer.", code, quote, "<reasoning>fenced example</reasoning>",
                     "After.", "Still visible.", "Later answer." })
            Assert.Contains(visible, text);
        Assert.Equal(reply, _host.Store.Messages(id)[1].Content);
        Assert.Empty(_provider.Requests);
    }
}

using Hermes.Core;

namespace Hermes.Web.Tests;

public sealed partial class WebToolsTests
{
    private const string ReaderAndSearch =
        """{"enabled":true,"browser_enabled":true,"search_backend":"tavily","keyless":true}""";

    [Theory]
    [InlineData(true, "policy")]
    [InlineData(true, "credential")]
    [InlineData(true, "pause")]
    [InlineData(true, "disconnect")]
    [InlineData(false, "policy")]
    [InlineData(false, "credential")]
    [InlineData(false, "pause")]
    [InlineData(false, "disconnect")]
    public async Task AttachedWebToolChecksTheSameAuthorityAfterAReview(bool search, string change)
    {
        using var reader = await ConnectAsync(ReaderAndSearch);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool rotated = false, paused = false;
        IReadOnlyList<string> Check() => paused ? throw new InvalidOperationException("blocked") :
            rotated ? ["changed"] : [Secret];
        Task<bool> Wait(ApprovalRequest request, CancellationToken token)
        {
            _prompts.Enqueue(request);
            reached.TrySetResult();
            return release.Task;
        }
        using var turn = await WebTools.OpenAsync(_home.FullName, Wait, TestToken, [Secret], new(reader, Check, Approve));
        var pending = turn.ExecuteAsync(search ? Search("reader fixture") : Fetch(Url), TestToken);
        await reached.Task.WaitAsync(TestTimeout, TestToken);
        Assert.Equal(search ? "web_search" : "web_extract", Assert.Single(_prompts).ToolName);
        switch (change)
        {
            case "policy": File.WriteAllText(Profile, "{}"); break;
            case "credential": rotated = true; break;
            case "pause": paused = true; break;
            case "disconnect": reader.Dispose(); break;
        }
        if (change == "disconnect") Withheld(await pending.WaitAsync(TestTimeout, TestToken));
        release.TrySetResult(true);
        Withheld(await pending.WaitAsync(TestTimeout, TestToken));
        Assert.Empty(_sent);
        Assert.Empty(_reviews);
    }

    [Theory]
    [InlineData("two-pages")]
    [InlineData("same-host")]
    [InlineData("cross-host")]
    [InlineData("search")]
    [InlineData("one-page")]
    public async Task AttachedWebToolCannotContinueAfterAChangeDuringTheFirstRequest(string scenario)
    {
        using var reader = await ConnectAsync(ReaderAndSearch);
        using var tools = await AttachAsync(reader);
        _send = (request, _) =>
        {
            File.WriteAllText(Profile, "{}");
            return scenario switch
            {
                "same-host" => Redirect("/redirected"),
                "cross-host" => Redirect("https://cdn.example.org/test"),
                "search" => Response("""{"results":[{"title":"Private text","url":"https://docs.example.org/guide"}]}""", "application/json"),
                _ => Response("Private text")
            };
        };
        var call = scenario switch
        {
            "search" => Search("offline question"),
            "two-pages" => Fetch(Url, "https://docs.example.org/second"),
            _ => Fetch(Url)
        };
        Withheld(await tools.ExecuteAsync(call, TestToken));
        Assert.Single(_sent);
        Assert.Single(_prompts);
        Assert.Empty(_reviews);
        Assert.Equal(0, reader.PageCount);
    }
}

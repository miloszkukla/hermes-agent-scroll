using System.Text.Json;

namespace Hermes.Cli.Tests;

public sealed class JourneyCommandTests
{
    [Fact]
    public async Task UseCountsTrackActivationAndDoNotCountPreview()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "release-plan", "--description", "Review text.", "Review the release plan.");
        await f.Ok("skills", "show", "release-plan");
        var before = await f.Ok("journey", "--json");
        Assert.Equal(0, Assert.Single(before.Json.GetProperty("nodes").EnumerateArray()).GetProperty("useCount").GetInt32());
        await f.Ok("--skills", "release-plan", "-z", "first turn");
        var chat = await f.RunWith("/skill release-plan\nsecond turn\n/release-plan third turn\n/journey\n/quit\n", true, "chat");
        Assert.True(chat.Code == 0, chat.Error);
        Assert.Contains("Learning journey", chat.Out);
        Assert.Equal(3, f.Requests.Count);
        await f.Ok("skills", "show", "release-plan");
        var rows = await f.Ok("learning", "list", "--json");
        var node = Assert.Single(rows.Json.EnumerateArray());
        Assert.Equal("release-plan", node.GetProperty("id").GetString());
        Assert.Equal(3, node.GetProperty("useCount").GetInt32());
        Assert.Empty((await f.Ok("-p", "other", "journey", "list", "--json")).Json.EnumerateArray());
    }

    [Fact]
    public async Task MemoryRequiresExplicitOptInAndTimelinesRespectTheSelectedRange()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "first", "--description", "First step.", "Plan the release.");
        await f.Ok("skills", "create", "second", "--description", "Second step.", "Review the checklist.");
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new
        {
            first = new { created_by = "agent", use_count = 3, last_used_at = 1700000000L },
            second = new { created_by = "agent", use_count = 1, last_used_at = 1702592000L }
        });
        await File.WriteAllBytesAsync(Path.Combine(f.Profile.Home, "skills", ".usage.json"), metadata, f.Token);
        await f.Ok("memory", "add", "Use the first guide for a private planning note.");
        var graph = await f.Ok("memory-graph", "--json");
        Assert.Equal(2, graph.Json.GetProperty("nodes").GetArrayLength());
        Assert.Empty(graph.Json.GetProperty("memory").EnumerateArray());
        Assert.DoesNotContain("private planning", graph.Out);
        var expanded = await f.Ok("journey", "--include-memory", "--json");
        Assert.Equal(3, expanded.Json.GetProperty("nodes").GetArrayLength());
        Assert.Contains("private planning", Assert.Single(expanded.Json.GetProperty("memory").EnumerateArray())
            .GetProperty("body").GetString());

        var early = await f.Ok("journey", "--reveal", "0", "--width", "42", "--height", "10", "--no-color");
        Assert.Contains("first", early.Out);
        Assert.DoesNotContain("second", early.Out);
        Assert.DoesNotContain('\u001b', early.Out);
        Assert.All(early.Out.Split('\n'), line => Assert.True(line.TrimEnd('\r').Length <= 42, line));
        var all = await f.Ok("journey", "--force-color");
        Assert.Contains("second", all.Out);
        Assert.Contains("\u001b[", all.Out);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("journey", "--reveal", "NaN")]
    [InlineData("journey", "--reveal", "1.01")]
    [InlineData("journey", "--height", "0")]
    [InlineData("journey", "--width", "400000")]
    [InlineData("journey", "--play")]
    [InlineData("journey", "--format", "stream-json")]
    [InlineData("journey", "--model", "unused")]
    [InlineData("learning", "--no-color", "--force-color")]
    [InlineData("memory", "--include-memory")]
    public async Task InvalidTimelineOptionsAndNonterminalPlaybackAreRejected(params string[] args)
    {
        using var f = new CliFixture();
        Assert.Equal(2, (await f.Run(args)).Code);
        Assert.Empty(f.Requests);
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Hermes.Web.Tests;

public sealed partial class WebToolsTests
{
    [Fact]
    public async Task ReaderFieldsAndReviewsRemainInertEvenAfterDecodingTheApprovedJson()
    {
        using var reader = await ConnectAsync();
        using var turn = await AttachAsync(reader);
        const string controls = "\u202e\u2066\u2029\u00ad\u200b\u034f\ufeff\ufe0f\u0007\u001b[31m\u009b\U000e0001";
        _send = (request, _) => request.RequestUri!.AbsolutePath == "/guide"
            ? Redirect("https://cdn.example.org/public")
            : Response($"<title>Title{controls}</title><body><pre>Hello 世界 📓{controls}\nSecond</pre>" +
                "<a href='/safe'>Safe</a><a href='/%E2%80%AEhidden'>Hidden</a></body>", "text/html");
        var first = await ViewAsync(turn, Navigate());
        var redisplayed = await ViewAsync(turn, Browse("snapshot"));
        Assert.NotEqual(Reference(first), Reference(redisplayed));
        Assert.Equal(Text(first).Replace(Reference(first), Reference(redisplayed)), Text(redisplayed));
        Assert.Contains("Hello 世界 📓", Text(first));
        Assert.Contains(@"\u202E", Text(first));
        Assert.Contains(@"\U000E0001", Text(first));
        Assert.Contains(@"\u202E", first.GetProperty("title").GetString());
        var safe = Assert.Single(first.GetProperty("links").EnumerateArray());
        Assert.Equal("https://cdn.example.org/safe", safe.GetProperty("url").GetString());
        Assert.Equal(first.GetRawText(), _reviews.First().Details);
        Assert.Equal(redisplayed.GetRawText(), _reviews.Last().Details);
        Assert.Equal(3, _prompts.Count);
        Assert.Equal(2, _reviews.Count);
        foreach (var request in _prompts.Concat(_reviews))
        {
            AssertDisplayable(request.Description);
            AssertDisplayable(request.Details);
        }
        foreach (var request in _reviews)
        {
            var data = JsonSerializer.Deserialize<JsonElement>(request.Details);
            foreach (var element in data.EnumerateObject().Select(field => field.Value)
                         .Concat(data.GetProperty("links")[0].EnumerateObject().Select(field => field.Value)))
                if (element.ValueKind == JsonValueKind.String)
                    AssertDisplayable(element.GetString()!);
        }
        static void AssertDisplayable(string text)
        {
            foreach (var rune in text.EnumerateRunes())
                Assert.False(Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                    UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
            Assert.DoesNotContain("\u034f", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\ufe0f", text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("\u202e")]
    [InlineData("\u2060")]
    [InlineData("\r\n")]
    [InlineData("\u0007")]
    public async Task ReaderRedactsKnownValuesSplitByHiddenControlsBeforePaging(string hidden)
    {
        using var reader = await ConnectAsync();
        using var turn = await AttachAsync(reader);
        _send = (_, _) => Response(new string('x', 3994) + Secret.Insert(6, hidden) + " visible");
        var page = await ViewAsync(turn, Navigate());
        var next = await ViewAsync(turn, Scroll());
        Assert.Equal(new string('x', 3994) + "*** visible", Text(page) + Text(next));
        Assert.All(_reviews, review => Assert.DoesNotContain("provider-token-value", review.Details));
    }

    [Theory]
    [InlineData("%E2%80%AE")]
    [InlineData("%25E2%2580%25AE")]
    [InlineData("\u2066")]
    [InlineData("%C2%85")]
    public async Task ReaderRejectsBidiAndControlDestinationsInsteadOfReviewingAnAlteredUrl(string marker)
    {
        using var reader = await ConnectAsync();
        using var turn = await AttachAsync(reader);
        Withheld(await turn.ExecuteAsync(Navigate(Url + marker + "path"), TestToken));
        Assert.Empty(_sent);
        Assert.Empty(_prompts);
        Assert.Empty(_reviews);
    }
}

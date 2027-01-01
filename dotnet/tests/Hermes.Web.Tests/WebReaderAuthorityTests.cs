using System.Text.Json;
using Hermes.Core;

namespace Hermes.Web.Tests;

public sealed partial class WebToolsTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"enabled":true}""")]
    [InlineData("""{"browser_enabled":true}""")]
    [InlineData("""{"enabled":true,"browser_enabled":true,"timeout":-1}""")]
    [InlineData("""{"enabled":true,"browser_enabled":true,"extra":"private"}""")]
    public async Task ReaderNeedsAnEnabledValidProfileBeforeConnecting(string body)
    {
        File.WriteAllText(Profile, body);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WebReader.CreateAsync(_home.FullName, [Secret], TestToken));
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain("private", failure.Message);
        Assert.DoesNotContain(_home.FullName, failure.Message);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task ReaderRequiresTheSameProfileAuthorityAndSecretsAtTurnAdmission()
    {
        using var reader = await ConnectAsync();
        var binding = new ReaderTurn(reader, () => [Secret], Approve);
        Assert.Equal("ReaderTurn", binding.ToString());
        var other = _home.CreateSubdirectory("other");
        File.WriteAllText(Path.Combine(other.FullName, "web.json"), ReaderSettings);
        var replaced = binding with { CheckAuthority = () => throw new InvalidOperationException(Secret) };
        foreach (var open in new Func<Task<WebTools>>[]
        {
            () => WebTools.OpenAsync(other.FullName, Approve, TestToken, [Secret], binding),
            () => WebTools.OpenAsync(_home.FullName, null, TestToken, [Secret], binding),
            () => WebTools.OpenAsync(_home.FullName, Approve, TestToken, [], binding),
            () => WebTools.OpenAsync(_home.FullName, Approve, TestToken, [Secret], replaced),
            () => WebTools.OpenAsync(_home.FullName, Approve, TestToken, [Secret], binding with { ReviewSnapshot = null! }),
            () => AttachAsync(reader, check: () => []),
            () => AttachAsync(reader, check: () => [Secret, "new-value"])
        })
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(open);
            Assert.Null(failure.InnerException);
            Assert.DoesNotContain(Secret, failure.ToString());
        }
        using var turn = await AttachAsync(reader);
        await turn.EnsureReaderAsync(TestToken);
        File.WriteAllText(Profile, """{"enabled":true,"browser_enabled":true,"timeout":15}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => AttachAsync(reader));
        await Assert.ThrowsAsync<InvalidOperationException>(() => turn.EnsureReaderAsync(TestToken));
        Withheld(await turn.ExecuteAsync(Navigate(), TestToken));
        File.WriteAllText(Profile, ReaderSettings);
        reader.Dispose();
        Assert.False(turn.ReaderAttached);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AttachAsync(reader));
        Assert.Empty(_sent);
        Assert.Empty(_reviews);
        Assert.Empty(_prompts);
    }

    [Theory]
    [InlineData("before", 0, 0, 0)]
    [InlineData("address", 1, 0, 0)]
    [InlineData("same-host", 1, 1, 0)]
    [InlineData("redirect", 2, 1, 0)]
    [InlineData("response", 1, 1, 0)]
    [InlineData("review", 1, 1, 1)]
    public async Task ReaderChecksRouteBeforeEveryDeliveryAndAfterEveryDecision(string revokedAt,
        int approvals, int network, int reviews)
    {
        using var reader = await ConnectAsync();
        var active = true;
        using var tools = await AttachAsync(reader, (_, _) =>
        {
            active = revokedAt != "review";
            return Task.FromResult(true);
        }, () => active ? [Secret] : throw new InvalidOperationException(Secret));
        _approve = request =>
        {
            if (revokedAt == "address" || revokedAt == "redirect" && request.Description.Contains("redirect"))
                active = false;
            return true;
        };
        _send = (_, _) =>
        {
            if (revokedAt == "redirect")
                return Redirect("https://cdn.example.org/page");
            if (revokedAt == "same-host")
            {
                active = false;
                return Redirect("/next");
            }
            if (revokedAt == "response")
                active = false;
            return Response("Unapproved text");
        };
        if (revokedAt == "before")
            active = false;
        Withheld(await tools.ExecuteAsync(Navigate(), TestToken));
        Assert.False(active);
        Assert.Equal(approvals, _prompts.Count);
        Assert.Equal(network, _sent.Count);
        Assert.Equal(reviews, _reviews.Count);
        Assert.Equal(0, reader.PageCount);
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.EnsureReaderAsync(TestToken));
    }

    [Theory]
    [InlineData("address")]
    [InlineData("review")]
    [InlineData("corrupt")]
    [InlineData("removed")]
    [InlineData("disabled")]
    [InlineData("secret")]
    public async Task ReaderPolicyOrCredentialChangeCannotReplaceApprovedHistory(string change)
    {
        using var reader = await ConnectAsync();
        using var initial = await AttachAsync(reader);
        _send = (request, _) => Response(request.RequestUri!.AbsolutePath);
        await ViewAsync(initial, Navigate());
        var secret = Secret;
        _approve = _ =>
        {
            if (change == "address")
                File.WriteAllText(Profile, "{}");
            return true;
        };
        using var current = await AttachAsync(reader, (_, _) =>
        {
            switch (change)
            {
                case "review":
                    File.WriteAllText(Profile, """{"enabled":true,"browser_enabled":true,"blocked_domains":["docs.example.org"]}""");
                    break;
                case "corrupt": File.WriteAllText(Profile, Secret); break;
                case "removed": File.Delete(Profile); break;
                case "disabled": File.WriteAllText(Profile, "{}"); break;
                case "secret": secret = "different-key"; break;
            }
            return Task.FromResult(true);
        }, () => [secret]);
        Withheld(await current.ExecuteAsync(Navigate(Url + "2"), TestToken));
        Assert.Equal(1, reader.PageCount);
        Assert.Equal(change == "address" ? 1 : 2, _sent.Count);
        Assert.Equal(_sent.Count, _reviews.Count);
        Withheld(await current.ExecuteAsync(Browse("snapshot"), TestToken));
        File.WriteAllText(Profile, ReaderSettings);
        _approve = _ => true;
        Assert.Equal("/guide", Text(await ViewAsync(initial, Browse("snapshot"))));
        Assert.Equal(1, reader.PageCount);
    }

    [Fact]
    public async Task ReaderChecksSearchKeyChangesAndRedactsItBeforePublication()
    {
        var variable = "HERMES_WEB_READER_TEST_" + Guid.NewGuid().ToString("N");
        const string key = "temporary-search-credential";
        Environment.SetEnvironmentVariable(variable, key);
        try
        {
            using var reader = await ConnectAsync(JsonSerializer.Serialize(new
            {
                enabled = true, browser_enabled = true, search_backend = "brave-free", key_variable = variable
            }));
            _send = (_, _) => Response($"Search key {key} <a href='/next?data={key}'>Next</a>", "text/html");
            using var current = await AttachAsync(reader, (_, _) =>
            {
                Environment.SetEnvironmentVariable(variable, "changed-value");
                return Task.FromResult(true);
            });
            Withheld(await current.ExecuteAsync(Navigate(), TestToken));
            var approved = Assert.Single(_reviews);
            Assert.DoesNotContain(key, approved.Details);
            var view = JsonSerializer.Deserialize<JsonElement>(approved.Details);
            Assert.Contains("Search key ***", Text(view));
            Assert.Empty(view.GetProperty("links").EnumerateArray());
            Assert.Equal(0, reader.PageCount);
            await Assert.ThrowsAsync<InvalidOperationException>(() => AttachAsync(reader));
            Withheld(await current.ExecuteAsync(Navigate(), TestToken));
            Assert.Single(_sent);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task AttachedExtractionHasIndependentStateAndKeepsItsOwnApprovals()
    {
        using var reader = await ConnectAsync();
        using var tools = await AttachAsync(reader);
        _send = (_, _) => Response("Plain content");
        Assert.Contains("Plain content", (await tools.ExecuteAsync(Fetch(Url), TestToken)).Content);
        Assert.Empty(_reviews);
        Assert.Equal(0, reader.PageCount);
        Withheld(await tools.ExecuteAsync(Browse("snapshot"), TestToken));
        await ViewAsync(tools, Navigate());
        Assert.Equal(1, reader.PageCount);
        Assert.Single(_reviews);
        Assert.Equal(new[] { "web_extract", "browser_navigate" }, _prompts.Select(p => p.ToolName));
        Assert.Equal(2, _sent.Count);
    }
}

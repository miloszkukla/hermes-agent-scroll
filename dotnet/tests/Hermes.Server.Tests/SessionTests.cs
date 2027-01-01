using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed class SessionTests
{
    [Fact]
    public async Task DiscoveryAndSessionLockOnlyOfferTheServerConfiguredModel()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var caps = await api.SendAsync(HttpMethod.Get, "/v1/capabilities");
        Assert.Equal("POST", caps.GetProperty("endpoints").GetProperty("session_model_lock").GetProperty("method").GetString());
        var options = await api.SendAsync(HttpMethod.Get, "/api/model/options");
        Assert.Equal("hermes-agent", options.GetProperty("model").GetString());
        Assert.DoesNotContain("localhost:11434", options.GetRawText());
        string id = await api.NewSessionAsync();
        string route = $"/api/sessions/{id}/model";
        await api.SendAsync(HttpMethod.Post, route, new { model = "other" }, HttpStatusCode.BadRequest);
        await api.SendAsync(HttpMethod.Post, route, new { model = "hermes-agent", provider = "other" }, HttpStatusCode.BadRequest);
        var locked = await api.SendAsync(HttpMethod.Post, route, new { model = "hermes-agent", provider = "hermes" });
        Assert.Equal("accepted", locked.GetProperty("runtime").GetProperty("model_lock").GetString());
        api.Host.Store.SetModel(id, "outdated");
        await api.SendAsync(HttpMethod.Post, "/v1/chat/completions", Chat("hello"), session: id);
        Assert.Equal("fixture", Assert.Single(api.Models));
    }

    [Fact]
    public async Task AWorkspaceChangeRemovesTheSessionFromHttpScope()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        string id = await api.NewSessionAsync();
        api.Host.Store.SetWorkspace(id, api.Host.Profile.Root);
        var list = await api.SendAsync(HttpMethod.Get, "/api/sessions");
        Assert.Empty(list.GetProperty("data").EnumerateArray());
        await api.SendAsync(HttpMethod.Get, "/api/sessions/" + id, expected: HttpStatusCode.NotFound);
        await api.SendAsync(HttpMethod.Post, "/v1/chat/completions", Chat("hello"), HttpStatusCode.NotFound, session: id);
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task PersistsMetadataAndHistoryWithoutReadingDesktopChats()
    {
        await using var api = new ApiFixture();
        var outside = api.Host.CreateChat("Personal");
        api.Host.Store.Append(outside.Id, new("user", "personal text"));
        await api.StartAsync();
        string id = await api.NewSessionAsync();
        var path = "/api/sessions/" + id;
        var list = await api.SendAsync(HttpMethod.Get, "/api/sessions");
        Assert.Equal(id, Assert.Single(list.GetProperty("data").EnumerateArray()).GetProperty("id").GetString());
        Assert.DoesNotContain("Personal", list.GetRawText());
        string other = "/api/sessions/" + outside.Id;
        foreach (var route in new[] { other, other + "/messages", other + "/messages/1" })
            await api.SendAsync(HttpMethod.Get, route, expected: HttpStatusCode.NotFound);
        await api.SendAsync(HttpMethod.Delete, other, expected: HttpStatusCode.NotFound);
        await api.SendAsync(HttpMethod.Post, other + "/fork", new { }, HttpStatusCode.NotFound);
        await api.SendAsync(HttpMethod.Post, "/v1/chat/completions", Chat("private"), HttpStatusCode.NotFound,
            session: outside.Id);
        Assert.Empty(api.Provider.Calls);
        Assert.Equal("personal text", Assert.Single(api.Host.Store.Messages(outside.Id)).Content);

        var patched = await api.SendAsync(HttpMethod.Patch, path, new { title = "Revised", pinned = true });
        Assert.True(patched.GetProperty("session").GetProperty("pinned").GetBoolean());
        var reply = await api.SendAsync(HttpMethod.Post, path + "/chat", new { input = "first" });
        Assert.Equal("hello first", reply.GetProperty("message").GetProperty("content").GetString());
        await api.SendAsync(HttpMethod.Post, path + "/chat", new { message = "second" });
        Assert.Equal(["first", "hello first", "second"], api.Provider.Calls.Last()
            .Where(m => m.Role != "system").Select(m => m.Content));
        await api.StopAsync();
        await api.StartAsync();
        var metadata = (await api.SendAsync(HttpMethod.Get, path)).GetProperty("session");
        Assert.Equal("Revised", metadata.GetProperty("title").GetString());
        Assert.Equal(4, metadata.GetProperty("message_count").GetInt32());
        Assert.Equal(26, metadata.GetProperty("input_tokens").GetInt32());

        var latest = await api.SendAsync(HttpMethod.Get, path + "/messages?limit=2&order=latest");
        Assert.True(latest.GetProperty("pagination").GetProperty("has_more").GetBoolean());
        Assert.Equal(["second", "hello second"], latest.GetProperty("data").EnumerateArray()
            .Select(m => m.GetProperty("content").GetString()));
        Assert.DoesNotContain("private reasoning", latest.GetRawText());
        var first = await api.SendAsync(HttpMethod.Get, path + "/messages?limit=2");
        long boundary = first.GetProperty("data")[1].GetProperty("id").GetInt64();
        var single = await api.SendAsync(HttpMethod.Get, $"{path}/messages/{boundary}");
        Assert.Equal("hello first", single.GetProperty("data").GetProperty("content").GetString());

        var child = await api.SendAsync(HttpMethod.Post, path + "/fork",
            new { title = "Detached", through_message_id = boundary }, HttpStatusCode.Created);
        Assert.Equal(id, child.GetProperty("session").GetProperty("parent_session_id").GetString());
        Assert.Equal(2, child.GetProperty("session").GetProperty("message_count").GetInt32());
        string branch = child.GetProperty("session").GetProperty("id").GetString()!;
        await api.SendAsync(HttpMethod.Patch, path, new { archived = true });
        await api.SendAsync(HttpMethod.Post, path + "/chat", new { message = "blocked" }, HttpStatusCode.Conflict);
        var archived = await api.SendAsync(HttpMethod.Get, "/api/sessions?archived=true");
        Assert.Single(archived.GetProperty("data").EnumerateArray());
        await api.SendAsync(HttpMethod.Delete, path);
        await api.SendAsync(HttpMethod.Get, path, expected: HttpStatusCode.NotFound);
        await api.SendAsync(HttpMethod.Get, "/api/sessions/" + branch);
        Assert.NotNull(api.Host.Store.Get(outside.Id));
    }

    [Fact]
    public async Task HistoryDoesNotExposePrivateCompactionSummaries()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        string id = await api.NewSessionAsync();
        string path = $"/api/sessions/{id}";
        await api.SendAsync(HttpMethod.Post, path + "/chat", new { input = "earlier" });
        await api.SendAsync(HttpMethod.Post, path + "/chat", new { input = "latest" });
        var firstReply = api.Host.Store.Messages(id)[1];
        api.Host.Store.Compact(id, firstReply.Sequence, new("user", "hidden summary"));
        var current = await api.SendAsync(HttpMethod.Get, path + "/messages");
        Assert.DoesNotContain("hidden summary", current.GetRawText());
        Assert.DoesNotContain("earlier", current.GetRawText());
        Assert.Equal(2, current.GetProperty("data").GetArrayLength());
        var original = await api.SendAsync(HttpMethod.Get, path + "/messages?include_compacted=true");
        Assert.DoesNotContain("hidden summary", original.GetRawText());
        Assert.Contains("earlier", original.GetRawText());
        Assert.Equal(4, original.GetProperty("data").GetArrayLength());
    }

    [Fact]
    public async Task ChatAcceptsFullHistoryThenContinuesViaSessionHeader()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var messages = new[]
        {
            new { role = "system", content = "Use metric units" },
            new { role = "user", content = "previous" },
            new { role = "assistant", content = "answer" },
            new { role = "user", content = "next" }
        };
        using var response = await api.Client.PostAsJsonAsync("/v1/chat/completions", new { messages }, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal("chat.completion", result.GetProperty("object").GetString());
        Assert.Equal("hello next", result.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal(18, result.GetProperty("usage").GetProperty("total_tokens").GetInt32());
        var request = Assert.Single(api.Provider.Calls);
        Assert.Contains("Use metric units", request[0].Content);
        Assert.DoesNotContain("profile-private", request[0].Content);
        Assert.DoesNotContain("profile-soul-private", request[0].Content);
        Assert.Empty(Assert.Single(api.Provider.ToolLists));
        Assert.Equal(["system", "user", "assistant", "user"], request.Select(x => x.Role));

        string id = response.Headers.GetValues("X-Hermes-Session-Id").Single();
        await api.SendAsync(HttpMethod.Post, "/v1/chat/completions", Chat("after"), session: id);
        Assert.Equal(["previous", "answer", "next", "hello next", "after"],
            api.Provider.Calls.Last().Skip(1).Select(m => m.Content));
        var page = await api.SendAsync(HttpMethod.Get, $"/api/sessions/{id}/messages");
        Assert.DoesNotContain("Use metric units", page.GetRawText());
        Assert.DoesNotContain("reasoning", page.GetRawText());
        Assert.Equal(6, page.GetProperty("data").GetArrayLength());
    }

    [Fact]
    public async Task NamedConversationPersistsAndDeletionForgetsItsKey()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        async Task<string> PostAsync(string content)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions");
            request.Headers.Add("X-Hermes-Session-Key", "case-42");
            request.Content = JsonContent.Create(Chat(content));
            using var reply = await api.Client.SendAsync(request, Token);
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            Assert.Equal("case-42", reply.Headers.GetValues("X-Hermes-Session-Key").Single());
            return reply.Headers.GetValues("X-Hermes-Session-Id").Single();
        }
        string first = await PostAsync("a");
        await api.StopAsync();
        await api.StartAsync();
        Assert.Equal(first, await PostAsync("b"));
        await api.SendAsync(HttpMethod.Delete, "/api/sessions/" + first);
        Assert.NotEqual(first, await PostAsync("c"));
        Assert.Equal(2, api.Provider.Calls.Last().Count);
    }

    [Fact]
    public async Task OnlyMatchingInlineImagesReachAVisionProfile()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        static object Image(string url) => new
        {
            messages = new[] { new { role = "user", content = new object[]
            {
                new { type = "text", text = "inspect" },
                new { type = "image_url", image_url = new { url } }
            } } }
        };
        const string png = "data:image/png;base64,iVBORw0KGgo=";
        const string route = "/v1/chat/completions";
        await api.SendAsync(HttpMethod.Post, route, Image(png), HttpStatusCode.BadRequest);
        api.Host.Configure(api.Host.Settings with { Vision = true });
        foreach (var url in new[] { "https://example.invalid", "file:///etc/hosts", "data:image/png;base64,QQ==",
            "data:image/jpeg;base64,iVBORw0KGgo=", "data:image/png;base64,!" })
            await api.SendAsync(HttpMethod.Post, route, Image(url), HttpStatusCode.BadRequest);
        Assert.Empty(api.Provider.Calls);
        await api.SendAsync(HttpMethod.Post, route, Image(png));
        var attachment = Assert.Single(Assert.Single(api.Provider.Calls)[^1].Attachments!);
        Assert.Equal("image/png", attachment.MediaType);
        Assert.Equal("iVBORw0KGgo=", attachment.DataBase64);
    }
}

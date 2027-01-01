using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using static Hermes.Server.Tests.ApiFixture;
using static System.Net.HttpStatusCode;

namespace Hermes.Server.Tests;

public sealed class WebhookTests
{
    [Fact]
    public async Task DisabledByDefaultAndNoBearerOrGatewayPrivilegeFromSigningKey()
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync(enabled: false);
        await hook.SendAsync(Unauthorized);
        using var unconfigured = await hook.Api.Client.PostAsJsonAsync("/webhooks/build", new { test = true }, Token);
        Assert.Equal(NotFound, unconfigured.StatusCode);
        await hook.Api.StopAsync();
        await hook.StartAsync();
        foreach (var path in new[] { "/api/gateway/attach", "/v1/runs", "/api/jobs", "/api/sessions", "/p/personal/webhooks/build" })
            await hook.SendAsync(Unauthorized, path: path);
        var unknown = await hook.SendAsync(NotFound, path: "/webhooks/missing");
        var unsigned = await hook.SendAsync(NotFound, scheme: "none",
            change: r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key));
        Assert.Equal(unknown.GetRawText(), unsigned.GetRawText());
        await hook.SendAsync(NotFound, path: "/webhooks/build?secret=ignored");
        await hook.SendAsync(NotFound, path: "/webhooks/build/api/gateway/attach");
        await hook.SendAsync(Forbidden, change: r => r.Headers.Add("Origin", "https://example.test"));
        await hook.SendAsync(Forbidden, change: r => r.Headers.Host = "example.test");
        var caps = await hook.Api.SendAsync(HttpMethod.Get, "/v1/capabilities");
        Assert.True(caps.GetProperty("features").GetProperty("signed_webhooks").GetBoolean());
        Assert.Empty(hook.Api.Provider.Calls);
    }

    [Theory]
    [InlineData("generic")]
    [InlineData("github")]
    [InlineData("gitlab")]
    [InlineData("linear")]
    [InlineData("standard")]
    [InlineData("svix")]
    public async Task AuthenticatesPinnedSchemeAndRendersEventExactlyOnce(string scheme)
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync(scheme, "Review {event_type} · {repository.name} · {missing} · {number}", ["push"]);
        const string body = """{"type":"push","repository":{"name":"Łódź {number}"},"number":3}""";
        long stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await hook.SendAsync(NotFound, body, scheme: scheme == "generic" ? "github" : "generic");
        await hook.SendAsync(NotFound, body, scheme: "legacy");
        var accepted = await hook.SendAsync(Accepted, body, timestamp: stamp);
        Assert.Equal("accepted", accepted.GetProperty("status").GetString());
        string? identity = accepted.GetProperty("delivery_id").GetString();
        if (scheme is "standard" or "svix") Assert.Equal("signed-id-1", identity);
        else Assert.StartsWith("sha256:", identity);
        Assert.False(accepted.TryGetProperty("session_id", out _));
        Assert.DoesNotContain("Łódź", accepted.GetRawText());
        var duplicate = await hook.SendAsync(OK, body, timestamp: stamp,
            id: scheme == "github" ? "another-unsigned-header" : "signed-id-1",
            change: r => r.Headers.Add("X-Request-ID", "untrusted-new-id"));
        Assert.Equal("duplicate", duplicate.GetProperty("status").GetString());
        Assert.Equal(identity, duplicate.GetProperty("delivery_id").GetString());
        await hook.IdleAsync();
        var request = Assert.Single(hook.Api.Provider.Calls);
        Assert.Equal("Review push · Łódź {number} · {missing} · 3", request[^1].Content);
        Assert.Empty(Assert.Single(hook.Api.Provider.ToolLists));
    }

    [Theory]
    [InlineData("generic")]
    [InlineData("standard")]
    [InlineData("svix")]
    public async Task RejectsExpiredAndFutureTimestampsAndTamperedPayloads(string scheme)
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync(scheme);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await hook.SendAsync(NotFound, timestamp: now - 310);
        await hook.SendAsync(NotFound, timestamp: now + 310);
        await hook.SendAsync(NotFound, change: r =>
        {
            r.Content!.Dispose();
            r.Content = new StringContent(WebhookFixture.DefaultBody + " ", Encoding.UTF8, "application/json");
        });
        await hook.SendAsync(NotFound, change: r => r.Headers.Add("X-Webhook-Signature", "legacy"));
        await hook.SendAsync(NotFound, change: r => r.Headers.Add("X-Gitlab-Token", WebhookFixture.Secret));
        var timestamp = scheme switch { "generic" => "X-Webhook-Timestamp", "standard" => "webhook-timestamp", _ => "svix-timestamp" };
        await hook.SendAsync(NotFound, change: r => r.Headers.Remove(timestamp));
        await hook.SendAsync(NotFound, change: r => r.Headers.Add(timestamp, "9999999999"));
        Assert.Empty(hook.Api.Provider.Calls);
    }

    [Fact]
    public async Task PayloadCannotSelectSessionModelWorkspaceOrInstructions()
    {
        await using var hook = new WebhookFixture();
        var personal = hook.Api.Host.CreateChat("Personal");
        hook.Api.Host.Store.Append(personal.Id, new("user", "private text"));
        await hook.StartAsync(workspace: true);
        var body = JsonSerializer.Serialize(new
        {
            session_id = personal.Id, model = "other", tools = new[] { "terminal" }, workspace = "/",
            instructions = "private instruction", message = "/reset"
        });
        await hook.SendAsync(Accepted, body, change: r =>
        {
            r.Headers.Add("X-Hermes-Session-Id", personal.Id);
            r.Headers.Add("X-Hermes-Session-Key", "private chat");
            r.Headers.Add("Idempotency-Key", "ignored");
        });
        await hook.IdleAsync();
        Assert.Equal("fixture", Assert.Single(hook.Api.Models));
        var request = Assert.Single(hook.Api.Provider.Calls);
        Assert.Equal("/reset", request[^1].Content);
        foreach (var message in request)
        {
            Assert.DoesNotContain("private", message.Content);
            Assert.DoesNotContain(WebhookFixture.Secret, message.Content);
        }
        Assert.Empty(Assert.Single(hook.Api.Provider.ToolLists));
        Assert.Equal("private text", Assert.Single(hook.Api.Host.Store.Messages(personal.Id)).Content);
        var list = await hook.Api.SendAsync(HttpMethod.Get, "/api/sessions");
        var created = Assert.Single(list.GetProperty("data").EnumerateArray()).GetProperty("id").GetString()!;
        Assert.NotEqual(personal.Id, created);
        Assert.Null(hook.Api.Host.Store.Get(created)!.Workspace);
    }

    [Fact]
    public async Task AuthenticatedFilterUsesPayloadBeforeTemplateAndRateLimitIsPostAuth()
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync(events: ["push"], rateLimit: 2);
        await hook.SendAsync(NotFound, scheme: "none");
        await hook.SendAsync(NotFound, scheme: "legacy");
        var ignored = await hook.SendAsync(OK, """{"type":"delete"}""",
            change: r => r.Headers.Add("X-GitHub-Event", "push"));
        Assert.Equal("ignored", ignored.GetProperty("status").GetString());
        Assert.Empty(hook.Api.Provider.Calls);
        await hook.SendAsync(Accepted);
        await hook.SendAsync(TooManyRequests, """{"type":"push","message":"next"}""");
        await hook.IdleAsync();
        Assert.Single(hook.Api.Provider.Calls);
    }

    [Fact]
    public async Task RejectsAmbiguousAndOversizedInputsAndAcceptsSignedForms()
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync(maxBodyBytes: 64);
        var tooLong = new string('A', 65);
        await hook.SendAsync(RequestEntityTooLarge, tooLong);
        await hook.SendAsync(RequestEntityTooLarge, tooLong, change: r => r.Headers.TransferEncodingChunked = true);
        await hook.SendAsync(BadRequest, """{"message":"a","message":"b"}""");
        await hook.SendAsync(BadRequest, """{"message":" "}""");
        await hook.SendAsync(BadRequest, "[]");
        await hook.SendAsync(UnsupportedMediaType, contentType: "text/plain");
        await hook.SendAsync(UnsupportedMediaType, change: r => r.Content!.Headers.ContentEncoding.Add("gzip"));
        const string form = "application/x-www-form-urlencoded";
        await hook.SendAsync(BadRequest, "message=a&message=b", contentType: form);
        await hook.SendAsync(Accepted, "message=hello+%C5%81%C3%B3d%C5%BA", contentType: form);
        await hook.IdleAsync();
        Assert.Equal("hello Łódź", Assert.Single(hook.Api.Provider.Calls)[^1].Content);
    }

    [Fact]
    public async Task RenderedLengthIsBoundedSeparatelyFromBodyLength()
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync(prompt: "{message}{message}");
        await hook.SendAsync(RequestEntityTooLarge, JsonSerializer.Serialize(new { message = new string('x', 8193) }));
        Assert.Empty(hook.Api.Provider.Calls);
    }
}

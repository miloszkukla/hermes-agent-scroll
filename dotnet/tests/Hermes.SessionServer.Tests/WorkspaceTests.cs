using Hermes.Core;
using Hermes.Gateway;

namespace Hermes.SessionServer.Tests;

public sealed class WorkspaceTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkspaceWritesRequireAnExactLiveApproval(bool grant)
    {
        await using var api = new LocalApi();
        Directory.CreateDirectory(Path.Combine(api.Root.FullName, ".git"));
        await File.WriteAllTextAsync(Path.Combine(api.Root.FullName, "AGENTS.md"), "private-parent-instructions", Token);
        api.Provider.Script = call => Task.FromResult(call.Messages[^1].Role == "tool"
            ? new ChatMessage("assistant", call.Messages[^1].IsError ? "declined" : "saved")
            : new ChatMessage("assistant", "", [new ToolCall("write-id", "write_file",
                """{"path":"result.md","content":"approved only"}""")]));
        await api.StartAsync(enableWorkspace: true);
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.CreateAsync(api.Root.FullName, cancellationToken: Token));
        var chat = await client.CreateAsync(api.Workspace, cancellationToken: Token);
        Assert.Equal(api.Workspace, chat.Cwd);
        await client.SubmitAsync(chat.Id, "write", cancellationToken: Token);
        var original = (await events.NextAsync("approval.request")).Prompt!;
        Assert.Contains("result.md", original.Text);
        Assert.False(File.Exists(Path.Combine(api.Workspace, "result.md")));
        await client.ReconnectAsync(Token);
        var resumed = (await events.NextAsync("session.snapshot")).Snapshot!;
        var prompt = Assert.Single(resumed.Prompts);
        Assert.Equal(original.Id, prompt.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RespondAsync(original, "once", Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RespondAsync(prompt, "always", Token));
        await client.RespondAsync(prompt, grant ? "once" : "deny", Token);
        var done = await events.NextAsync("message.complete");
        Assert.Equal(grant ? "saved" : "declined", done.Text);
        Assert.Equal(grant, File.Exists(Path.Combine(api.Workspace, "result.md")));
        if (grant) Assert.Equal("approved only", await File.ReadAllTextAsync(Path.Combine(api.Workspace, "result.md"), Token));
        Assert.Contains(events.All, e => e.Type == "tool.start" && e.Text == "write_file");
        Assert.Contains(events.All, e => e.Type == "approval.settled");
        Assert.Contains(events.All, e => e.Type == "tool.complete");
        var names = api.Provider.Calls.First().Tools.Select(t => t.Name).Order().ToArray();
        Assert.Equal(["clarify", "patch", "read_file", "search_files", "todo_list", "write_file"], names);
        Assert.DoesNotContain(api.Provider.Calls.First().Messages, m => m.Content.Contains("private-instructions"));
        Assert.DoesNotContain(api.Provider.Calls.First().Messages, m => m.Content.Contains("private-parent-instructions"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RespondAsync(prompt, "once", Token));
    }

    [Fact]
    public async Task ClarificationCanBeAnsweredFromASecondViewer()
    {
        await using var api = new LocalApi();
        api.Provider.Script = call => Task.FromResult(call.Messages[^1].Role == "tool"
            ? new ChatMessage("assistant", call.Messages[^1].Content)
            : new ChatMessage("assistant", "", [new ToolCall("ask", "clarify",
                """{"questions":[{"question":"Which?","choices":["one","two"]}]}""")]));
        await api.StartAsync(enableWorkspace: true);
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        await client.SubmitAsync(id, "question", cancellationToken: Token);
        var first = (await events.NextAsync("clarify.request")).Prompt!;
        await using var responder = await api.ConnectAsync();
        var second = Assert.Single((await responder.ResumeAsync(id, Token)).Prompts);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(["one", "two"], second.Choices);
        await responder.RespondAsync(second, "two", Token);
        Assert.Contains("two", (await events.NextAsync("message.complete")).Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RespondAsync(first, "one", Token));
    }

    [Fact]
    public async Task WorkspaceScopeDoesNotCarryAcrossLaunches()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var rest = api.Registry.Create("REST");
        string workspaceId;
        await api.StartAsync(enableWorkspace: true);
        await using (var enabled = await api.ConnectAsync())
        {
            await Assert.ThrowsAsync<GatewayRpcException>(() => enabled.ResumeAsync(rest.Id, Token));
            workspaceId = (await enabled.CreateAsync(cancellationToken: Token)).Id;
            Assert.Equal(workspaceId, Assert.Single(await enabled.ListAsync(cancellationToken: Token)).Id);
        }

        await api.StartAsync();
        await using var chatOnly = await api.ConnectAsync();
        Assert.Equal(rest.Id, Assert.Single(await chatOnly.ListAsync(cancellationToken: Token)).Id);
        await Assert.ThrowsAsync<GatewayRpcException>(() => chatOnly.ResumeAsync(workspaceId, Token));
        await Assert.ThrowsAsync<GatewayRpcException>(() => chatOnly.RequestAsync("session.transcript",
            new { session_id = workspaceId }, Token));
    }

    [Fact]
    public async Task OnlyStagedImageBytesAreAcceptedAndPathsNeverReadFromViewerInput()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.RequestAsync("prompt.submit",
            new { session_id = id, text = "read", attachments = new[] { new { path = api.Host.Profile.SettingsPath, mime = "image/png" } } }, Token));
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.SubmitImagesAsync(id, "invalid",
            [new("fake.png", "image/png", Convert.ToBase64String("plain text"u8))], cancellationToken: Token));
        var image = new ChatAttachment("one.gif", "image/gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        await client.SubmitImagesAsync(id, "caption", [image], cancellationToken: Token);
        await events.NextAsync("message.complete");
        Assert.Equal(image, Assert.Single(Assert.Single(api.Provider.Calls).Messages[^1].Attachments!));
        Assert.Contains("caption", (await client.ResumeAsync(id, Token)).Messages[0].Content);
    }
}

using System.Text.Json;
using Hermes.Core;
using Hermes.Gateway;

namespace Hermes.SessionServer.Tests;

public sealed class TodoSnapshotTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WorkspacePlanSurvivesFreshViewersAndTranscriptOmissionAndClearsAtANewRevision()
    {
        await using var api = new LocalApi();
        api.Provider.Script = call => Task.FromResult(call.Messages[^1].Role == "tool"
            ? new ChatMessage("assistant", "Saved")
            : new ChatMessage("assistant", "", [new ToolCall("plan-" + call.Messages[^1].Content, "todo_list",
                call.Messages[^1].Content == "clear" ? """{"todos":[]}""" : """
                {"todos":[{"id":"a","content":"Review","status":"in_progress"},
                          {"id":"b","content":"Verify","parent":"a"}]}
                """)]));
        await api.StartAsync(enableWorkspace: true);
        string id;
        await using (var client = await api.ConnectAsync())
        {
            var events = new Events(client);
            var chat = await client.CreateAsync(cancellationToken: Token);
            Assert.Null(chat.TodoState);
            id = chat.Id;
            await client.SubmitAsync(id, "plan", cancellationToken: Token);
            var plan = Assert.IsType<GatewayTodoState>((await events.NextAsync("todo.updated")).TodoState);
            Assert.Equal(1, plan.Revision);
            Assert.Equal([new GatewayTodo("a", "Review", "in_progress", null),
                new GatewayTodo("b", "Verify", "pending", "a")], plan.Todos);
            await events.NextAsync("message.complete");
        }

        await api.StartAsync(enableWorkspace: true);
        await using (var viewer = await api.ConnectAsync())
        {
            var events = new Events(viewer);
            var snapshot = await viewer.RequestAsync("session.resume", new { session_id = id, omit_messages = true }, Token);
            Assert.Empty(snapshot.GetProperty("messages").EnumerateArray());
            Assert.Equal(2, snapshot.GetProperty("todo_state").GetProperty("todos").GetArrayLength());
            var resumed = await viewer.ResumeAsync(id, Token);
            Assert.Equal("Verify", resumed.TodoState!.Todos[1].Content);
            Assert.Null((await viewer.CreateAsync(cancellationToken: Token)).TodoState);
            await viewer.SubmitAsync(id, "clear", cancellationToken: Token);
            var clear = Assert.IsType<GatewayTodoState>((await events.NextAsync("todo.updated")).TodoState);
            Assert.Equal(2, clear.Revision);
            Assert.Empty(clear.Todos);
            await events.NextAsync("message.complete");
            var saved = (await viewer.ResumeAsync(id, Token)).TodoState;
            Assert.Equal(2, saved!.Revision);
            Assert.Empty(saved.Todos);
        }

        await api.StartAsync();
        await using var otherScope = await api.ConnectAsync();
        await Assert.ThrowsAsync<GatewayRpcException>(() => otherScope.ResumeAsync(id, Token));
        var empty = await otherScope.CreateAsync(cancellationToken: Token);
        var receipt = await otherScope.RequestAsync("session.resume", new { session_id = empty.Id, omit_messages = true }, Token);
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("todo_state").ValueKind);
    }
}

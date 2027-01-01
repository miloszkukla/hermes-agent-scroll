using Hermes.Core;
using Hermes.Storage;
using Microsoft.Data.Sqlite;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task McpPickerRejectsBackgroundWorkIncludingDuringApproval(bool otherClient, bool duringReview)
    {
        SavePickerConfig();
        var id = _host.CreateInteractiveChat(workspace: _workspace).Id;
        using var other = new AgentHost(_profile, _ => _provider, _channels);
        var owner = otherClient ? other : _host;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(20));
        var entered = Signal();
        var release = Signal();
        _provider.Respond = async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new("assistant", "Verified");
        };

        using var picker = duringReview ? await OpenPicker(id) : null;
        SideJobHandle? job = null;
        async Task<bool> Launch(ApprovalRequest? request, CancellationToken ct)
        {
            job = await owner.StartSideJobAsync(id, SideJobKind.Background, "Independent", Allow, ct);
            Assert.NotNull(job);
            await entered.Task.WaitAsync(lifetime.Token);
            Assert.Equal(SideJobStatus.Running, Assert.Single(_host.Store.SideJobs(id)).Status);
            return true;
        }

        try
        {
            if (picker == null)
            {
                await Launch(null, lifetime.Token);
                await Assert.ThrowsAsync<InvalidOperationException>(() => OpenPicker(id));
            }
            else
            {
                var server = picker.Inventory.Servers.Single(s => s.Enabled);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    picker.SetEnabledAsync(server, false, Launch, lifetime.Token));
            }
            Assert.False(_host.ChatInUse(id));
            Assert.Equal(McpConfig, File.ReadAllText(McpPath));
        }
        finally
        {
            release.TrySetResult();
            if (job != null) await job.Completion.WaitAsync(lifetime.Token);
        }
        Assert.Equal(SideJobStatus.Completed, Assert.Single(_host.Store.SideJobs(id)).Status);
        using var approved = await OpenPicker(id);
        Assert.True(approved.Inventory.Enabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task McpPickerRejectsUnrecordedSideWorkAndUnresolvedJobApproval(bool sideQuestion)
    {
        SavePickerConfig();
        var id = _host.CreateInteractiveChat(workspace: _workspace).Id;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(20));
        var entered = Signal();
        var release = Signal();
        _provider.Respond = async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new("assistant", "Done");
        };
        Task task = sideQuestion ? _host.AskSideQuestionAsync(id, "Question", lifetime.Token) :
            _host.StartSideJobAsync(id, SideJobKind.Background, "Independent", async (_, ct) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return false;
            }, lifetime.Token);
        try
        {
            await entered.Task.WaitAsync(lifetime.Token);
            Assert.Empty(_host.Store.SideJobs(id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => OpenPicker(id));
            Assert.False(_host.ChatInUse(id));
        }
        finally
        {
            release.TrySetResult();
            await task.WaitAsync(lifetime.Token);
        }
        using var approved = await OpenPicker(id);
        Assert.Equal(McpConfig, File.ReadAllText(McpPath));
    }

    [Theory]
    [InlineData("Codex app-server")]
    [InlineData("Local GGUF · fixture")]
    [InlineData(null)]
    public async Task McpPickerCannotUseAnIsolatedRouteOrAQueuedChat(string? origin)
    {
        SavePickerConfig();
        var chat = _host.CreateInteractiveChat(workspace: _workspace);
        if (origin == null) _host.Store.EnqueueInput(chat.Id, "One", []);
        else
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = _profile.SessionsPath, Pooling = false
            }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE session_routes SET origin=$origin, destination='isolated' WHERE session_id=$id";
            command.Parameters.AddWithValue("$origin", origin);
            command.Parameters.AddWithValue("$id", chat.Id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => OpenPicker(chat.Id));
        Assert.False(_host.ChatInUse(chat.Id));
        Assert.Equal(McpConfig, File.ReadAllText(McpPath));
        Assert.Empty(_routes);
    }
}

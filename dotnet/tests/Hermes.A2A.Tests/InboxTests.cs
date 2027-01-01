using System.Text.Json;
using Hermes.Core;

namespace Hermes.A2A.Tests;

public sealed class InboxTests : IDisposable
{
    const string Alice = "synthetic-alice-credential-123456";
    const string Bob = "synthetic-bob-credential-123456";
    const string Api = "unrelated-fixture-api-credential";
    readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-a2a-in-");
    static CancellationToken Token => TestContext.Current.CancellationToken;
    string Config => Path.Combine(_home.FullName, "config.json");

    InboundSettings Configure(int turns = 5, int rate = 60, string second = Bob)
    {
        File.WriteAllText(Config, JsonSerializer.Serialize(new
        {
            name = "Test operator", maxTurns = turns, rateLimit = rate, callers = new[]
            {
                new { name = "alice", tokenVariable = "ALICE" }, new { name = "bob", tokenVariable = "BOB" }
            }
        }));
        return new InboundSettings(Config, null, Api, name => name == "ALICE" ? Alice : second);
    }

    public void Dispose() => _home.Delete(true);

    [Theory]
    [InlineData(Alice)]
    [InlineData(Api)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("do-not-accept-newline-credentials\n")]
    public void TokensMustBeDedicatedAndNonempty(string value)
    {
        var error = Assert.Throws<ArgumentException>(() => Configure(second: value));
        if (value.Length > 0) Assert.DoesNotContain(value, error.ToString());
    }

    [Fact]
    public void CredentialsAndRequestBudgetsAreScopedToEachCaller()
    {
        var settings = Configure(rate: 2);
        Assert.Equal("alice", settings.Authenticate("Bearer " + Alice));
        Assert.Equal("bob", settings.Authenticate("bearer " + Bob));
        Assert.Null(settings.Authenticate("Basic " + Bob));
        Assert.Null(settings.Authenticate("Bearer " + Api));
        Assert.Null(settings.Authenticate(null));
        var now = DateTimeOffset.UtcNow;
        Assert.True(settings.Admit("alice", now));
        Assert.True(settings.Admit("alice", now));
        Assert.False(settings.Admit("alice", now.AddSeconds(59)));
        Assert.True(settings.Admit("bob", now));
        Assert.True(settings.Admit("alice", now.AddMinutes(1)));
        Assert.Equal("*** *** ***", settings.Clean($"{Alice} {Bob} {Api}"));
    }

    [Fact]
    public async Task CredentialBearingIdentifiersNeverReachStorageOrTheProvider()
    {
        int calls = 0;
        await using var inbox = new Inbox(_home.FullName, "profile", Configure(), (_, _) =>
        {
            calls++;
            return Task.FromResult("answered");
        }, Token);
        Assert.Throws<ArgumentException>(() => inbox.Submit("alice", Alice, "context", "hello"));
        Assert.Throws<ArgumentException>(() => inbox.Submit("alice", "m1", "prefix-" + Bob, "hello"));
        var records = JsonSerializer.SerializeToElement(inbox.List("alice", null, null, 0, 100, true));
        Assert.Equal(0, records.GetProperty("totalSize").GetInt32());
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task AdmissionGateKeepsInFlightAndCompletedReceiptsWithoutClaimingRefusedMessages()
    {
        bool paused = false;
        int calls = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var inbox = new Inbox(_home.FullName, "profile", Configure(), async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(token);
            return "answer";
        }, Token, () =>
        {
            if (paused) throw new InvalidOperationException("Paused.");
        });
        var original = inbox.Submit("alice", "m1", "ctx", "accepted");
        paused = true;
        try
        {
            Assert.Same(original.Completion, inbox.Submit("alice", "m1", "ctx", "accepted").Completion);
            Assert.Throws<PeerError>(() => inbox.Submit("alice", "m1", "ctx", "changed"));
            Assert.Throws<InvalidOperationException>(() => inbox.Submit("alice", "m2", "ctx", "later"));
            var records = JsonSerializer.SerializeToElement(inbox.List("alice", null, null, 0, 100, true));
            Assert.Equal(1, records.GetProperty("totalSize").GetInt32());
        }
        finally { release.TrySetResult(); }
        var completed = await original.Completion.WaitAsync(Token);
        Assert.Equal(Protocol.Completed, completed.State);
        Assert.Equal(completed, inbox.Submit("alice", "m1", "ctx", "accepted").Snapshot);
        Assert.Equal(1, calls);
        paused = false;
        var next = inbox.Submit("alice", "m2", "ctx", "later");
        Assert.Equal(Protocol.Completed, (await next.Completion.WaitAsync(Token)).State);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RepeatedInFlightRequestJoinsOneTaskAndCancellationWinsOverALateReply()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var settings = Configure();
        await using (var inbox = new Inbox(_home.FullName, "profile", settings, async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            using var registration = token.Register(() => canceled.TrySetResult());
            started.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            return "late-reply";
        }, Token))
        {
            var first = inbox.Submit("alice", "m1", "ctx", "hello");
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
                var again = inbox.Submit("alice", "m1", "ctx", "hello");
                Assert.Same(first.Completion, again.Completion);
                Assert.Equal(-32051, Assert.Throws<PeerError>(() =>
                    inbox.Submit("alice", "m2", "ctx", "competing")).Code);
                Assert.Equal(-32001, Assert.Throws<PeerError>(() => inbox.Cancel("bob", first.Snapshot.Id)).Code);
                Assert.Equal(Protocol.Working, inbox.Get("alice", first.Snapshot.Id).Snapshot.State);
                Assert.Equal(Protocol.Canceled, inbox.Cancel("alice", first.Snapshot.Id).State);
                Assert.Equal(Protocol.Canceled, (await first.Completion.WaitAsync(Token)).State);
                await canceled.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
                Assert.Equal(1, calls);
            }
            finally { release.TrySetResult(); }
        }
        await using var reopened = new Inbox(_home.FullName, "profile", settings, (_, _) =>
            throw new InvalidOperationException(), Token);
        var record = reopened.Submit("alice", "m1", "ctx", "hello").Snapshot;
        Assert.Equal(Protocol.Canceled, record.State);
        Assert.Empty(record.Reply);
        Assert.Equal(-32002, Assert.Throws<PeerError>(() => reopened.Cancel("alice", record.Id)).Code);
    }

    [Fact]
    public async Task ClarificationPersistsOnlyWithinItsOwnerAndTheTurnCapHasAStrictBoundary()
    {
        var logs = new List<IReadOnlyList<ChatMessage>>();
        await using var inbox = new Inbox(_home.FullName, "scope", Configure(turns: 2), (messages, _) =>
        {
            logs.Add(messages);
            return Task.FromResult(messages.Count == 1 ? "[INPUT_REQUIRED] Any preference?" : "Done " + Bob);
        }, Token);
        var first = await inbox.Submit("alice", "m1", null, "begin").Completion.WaitAsync(Token);
        Assert.Equal(Protocol.InputRequired, first.State);
        Assert.Equal("Any preference?", first.Reply);
        var again = inbox.Submit("alice", "m1", null, "begin");
        Assert.Equal(first.Id, again.Snapshot.Id);
        var result = await inbox.Submit("alice", "m2", first.Context, "blue").Completion.WaitAsync(Token);
        Assert.Equal(Protocol.Completed, result.State);
        Assert.Equal("Done ***", result.Reply);
        Assert.Equal(["user", "assistant", "user"], logs[1].Select(call => call.Role));
        Assert.Equal(-32051, Assert.Throws<PeerError>(() =>
            inbox.Submit("alice", "m3", first.Context, "extra")).Code);
        var bob = await inbox.Submit("bob", "m1", first.Context, "fresh").Completion.WaitAsync(Token);
        Assert.Equal(Protocol.InputRequired, bob.State);
        Assert.Single(logs.Last());
        var page = JsonSerializer.SerializeToElement(inbox.List("alice", first.Context, null, 0, 1, false));
        Assert.Equal(2, page.GetProperty("totalSize").GetInt32());
        Assert.Equal("1", page.GetProperty("nextPageToken").GetString());
        Assert.False(page.GetProperty("tasks")[0].GetProperty("artifacts").ValueKind == JsonValueKind.Array);
    }

    [Fact]
    public async Task ProviderFailureDoesNotLeakDetailsOrPolluteTheNextConversation()
    {
        int calls = 0;
        await using var inbox = new Inbox(_home.FullName, "scope", Configure(), (messages, _) =>
        {
            if (++calls == 1) throw new InvalidOperationException("private " + Alice);
            return Task.FromResult(messages.Count.ToString());
        }, Token);
        var failed = await inbox.Submit("alice", "one", "ctx", "first").Completion.WaitAsync(Token);
        Assert.Equal(Protocol.Failed, failed.State);
        Assert.Empty(failed.Reply);
        Assert.DoesNotContain(Alice, JsonSerializer.Serialize(failed.Wire()));
        var next = await inbox.Submit("alice", "two", "ctx", "second").Completion.WaitAsync(Token);
        Assert.Equal("1", next.Reply);
    }
}

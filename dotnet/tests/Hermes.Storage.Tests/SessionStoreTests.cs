using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class SessionStoreTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-store-");
    private string Database => Path.Combine(_home.FullName, "conversations.db");
    public void Dispose() => _home.Delete(true);

    [Fact]
    public void ChangeMarkerDistinguishesForeignAndSameHandleWritesWithoutObservingReads()
    {
        using var owner = new SessionStore(Database);
        using var peer = new SessionStore(Database);
        var id = owner.Create().Id;
        var first = owner.ChangeMarker();
        _ = owner.Observe(id);
        Assert.Equal(first, owner.ChangeMarker());
        owner.SaveDraft(id, "my edit");
        var second = owner.ChangeMarker();
        Assert.NotEqual(first.Local, second.Local);
        peer.Rename(id, "Another editor");
        Assert.NotEqual(second.External, owner.ChangeMarker().External);
    }

    [Fact]
    public void Api_marker_survives_restart_and_search_but_private_forks_are_writable()
    {
        string id;
        using (var store = new SessionStore(Database))
        {
            id = store.Create("Webhook", apiManaged: true).Id;
            store.Append(id, new("user", "Build complete"));
        }
        using var reopened = new SessionStore(Database);
        Assert.True(Assert.Single(reopened.Browse()).ApiManaged);
        Assert.True(Assert.Single(reopened.Browse("build")).ApiManaged);
        Assert.True(Assert.Single(reopened.Search("complete")).Session.ApiManaged);
        Assert.True(Assert.Single(reopened.List()).ApiManaged);
        Assert.True(reopened.Get(id)!.ApiManaged);
        Assert.Throws<InvalidOperationException>(() => reopened.SaveDraft(id, "Private draft"));
        Assert.Throws<InvalidOperationException>(() => reopened.EnqueueInput(id, "Private message", []));
        var local = reopened.Branch(id);
        Assert.False(local.ApiManaged);
        reopened.SaveDraft(local.Id, "Private draft");
        Assert.Equal("Private draft", reopened.Get(local.Id)!.Draft);
        Assert.Empty(reopened.Get(id)!.Draft);
        Assert.True(reopened.Branch(id, apiManaged: true).ApiManaged);
    }

    [Fact]
    public void Restart_preserves_message_order_metadata_and_session_settings()
    {
        string id;
        var earlier = DateTimeOffset.UtcNow.AddDays(-1);
        using (var store = new SessionStore(Database))
        {
            id = store.Create().Id;
            store.SetModel(id, "local-model");
            store.SetWorkspace(id, "/workspace");
            store.Rename(id, "   Plan\nfor\u202e   next week  ");
            store.SaveDraft(id, "keep\nme");
            store.Pin(id, true);
            store.AddUsage(id, 90, 12);
            store.AddUsage(id, 10, 3);
            store.AppendBatch(id, [
                new("user", "inspect this", Attachments: [new("test.png", "image/png", "ZXhhbXBsZQ==")]),
                new("assistant", "", [new("call", "inspect", "{}")], Reasoning: "Read requested file"),
                new("tool", "Missing file", ToolCallId: "call", ToolName: "inspect", IsError: true, Timestamp: earlier)
            ]);
        }

        using var reopened = new SessionStore(Database);
        var session = Assert.Single(reopened.List());
        Assert.Equal(id, session.Id);
        Assert.Equal("Plan for next week", session.Title);
        Assert.Equal("/workspace", session.Workspace);
        Assert.Equal("local-model", session.Model);
        Assert.Equal(100, session.InputTokens);
        Assert.Equal(15, session.OutputTokens);
        Assert.Equal(3, session.MessageCount);
        Assert.True(session.Pinned);
        Assert.Equal("keep\nme", session.Draft);
        var rows = reopened.Messages(id);
        Assert.Equal(["user", "assistant", "tool"], rows.Select(x => x.Role));
        Assert.True(rows[0].Sequence < rows[1].Sequence && rows[1].Sequence < rows[2].Sequence);
        Assert.Equal("test.png", Assert.Single(rows[0].Attachments!).Name);
        Assert.Equal("Read requested file", rows[1].Reasoning);
        Assert.Equal(new ToolCall("call", "inspect", "{}"), Assert.Single(rows[1].ToolCalls!));
        Assert.Equal("call", rows[2].ToolCallId);
        Assert.Equal("inspect", rows[2].ToolName);
        Assert.True(rows[2].IsError);
        Assert.Equal(earlier, rows[2].Timestamp);
    }

    [Fact]
    public void Profiles_scope_every_read_and_mutation_even_if_session_id_is_known()
    {
        using var first = new SessionStore(Database);
        using var other = new SessionStore(Database, "work");
        string id = first.Create("private").Id;
        var turn = first.Append(id, new ChatMessage("user", "private text"));
        Assert.Null(other.Get(id));
        Assert.Empty(other.List());
        Assert.Empty(other.Messages(id));
        Assert.Empty(other.ActiveMessages(id));
        Assert.Empty(other.Search("private"));
        Assert.Throws<KeyNotFoundException>(() => other.Pin(id, true));
        Assert.Throws<KeyNotFoundException>(() => other.AddUsage(id, 50, 20));
        Assert.Throws<KeyNotFoundException>(() => other.SaveDraft(id, "overwrite"));
        Assert.Throws<KeyNotFoundException>(() => other.Append(id, new("assistant", "wrong profile")));
        Assert.Throws<KeyNotFoundException>(() => other.Branch(id));
        Assert.Throws<KeyNotFoundException>(() => other.Compact(id, turn.Sequence, new("user", "summary")));
        Assert.Throws<KeyNotFoundException>(() => other.Delete(id));
        Assert.Equal(turn, Assert.Single(first.Messages(id)));
    }

    [Fact]
    public void A_bad_append_rolls_back_both_messages_and_their_search_index()
    {
        using var store = new SessionStore(Database);
        var session = store.Create();
        Assert.Throws<ArgumentException>(() => store.AppendBatch(session.Id, [new("user", "needle"), new("", "oops")]));
        Assert.Empty(store.Messages(session.Id));
        Assert.Empty(store.Search("needle"));
        Assert.Equal(session, store.Get(session.Id));
    }

    [Fact]
    public void Branching_and_retry_keep_independent_prefixes_and_the_original_turn()
    {
        using var store = new SessionStore(Database);
        string parent = store.Create("Project", "/project", "model").Id;
        var rows = store.AppendBatch(parent, [new("user", "one"), new("assistant", "two"), new("user", "three")]);
        var full = store.Branch(parent);
        var prior = store.BranchBefore(parent, rows[^1].Sequence);
        var empty = store.BranchBefore(parent, rows[0].Sequence);
        var exact = store.Branch(parent, rows[0].Sequence);
        Assert.Equal(parent, full.ParentId);
        Assert.Equal("Project #2", full.Title);
        Assert.Equal("Project #3", prior.Title);
        Assert.Equal("/project", full.Workspace);
        Assert.Equal("model", full.Model);
        Assert.Equal(3, full.MessageCount);
        Assert.Equal(2, prior.MessageCount);
        Assert.Equal(0, empty.MessageCount);
        Assert.Equal(1, exact.MessageCount);
        Assert.Throws<ArgumentException>(() => store.BranchBefore(parent, rows[1].Sequence));
        Assert.Throws<ArgumentException>(() => store.Branch(parent, store.Messages(full.Id)[0].Sequence));
        store.Append(prior.Id, new("user", "edit"));
        Assert.Equal("three", store.Messages(parent)[^1].Content);
        store.Delete(parent);
        Assert.Null(store.Get(full.Id)!.ParentId);
        Assert.Equal(["one", "two", "edit"], store.Messages(prior.Id).Select(x => x.Content));
    }

    [Fact]
    public void Compacting_keeps_originals_searchable_rolls_up_old_summaries_and_preserves_a_late_append()
    {
        using var store = new SessionStore(Database);
        string id = store.Create().Id;
        var rows = store.AppendBatch(id, [
            new("user", "head"), new("assistant", "first marker"), new("user", "second turn"),
            new("assistant", "third turn"), new("user", "tail")
        ]);
        var late = store.Append(id, new("assistant", "late"));
        store.Compact(id, rows[2].Sequence, new("user", "summary one"), rows[0].Sequence);
        Assert.Equal(["head", "summary one", "third turn", "tail", "late"], store.ActiveMessages(id).Select(x => x.Content));
        Assert.Equal(rows[2].Sequence, store.ActiveMessages(id)[1].Sequence);
        store.Compact(id, rows[3].Sequence, new("user", "summary two"), rows[0].Sequence);
        Assert.Equal(["head", "summary two", "tail", "late"], store.ActiveMessages(id).Select(x => x.Content));
        Assert.Equal(["head", "tail", "late"], store.VisibleActiveMessages(id).Select(x => x.Content));
        Assert.Equal(rows.Concat([late]), store.Messages(id));
        Assert.Equal(rows[1].Sequence, Assert.Single(store.Search("marker")).Sequence);
        Assert.Empty(store.Search("summary"));
        Assert.Equal(6, store.Get(id)!.MessageCount);
        Assert.Throws<ArgumentException>(() => store.Compact(id, rows[1].Sequence, new("user", "obsolete")));
        Assert.Equal("summary two", store.ActiveMessages(id)[1].Content);
    }

    [Fact]
    public void A_boundary_cannot_split_a_multi_tool_exchange()
    {
        using var store = new SessionStore(Database);
        string id = store.Create().Id;
        var rows = store.AppendBatch(id, [
            new("user", "run tools"),
            new("assistant", "", [new("one", "first", "{}"), new("two", "second", "{}")]),
            new("tool", "result one", ToolCallId: "one"),
            new("tool", "result two", ToolCallId: "two"),
            new("assistant", "done")
        ]);
        Assert.Throws<ArgumentException>(() => store.Compact(id, rows[1].Sequence, new("user", "partial")));
        Assert.Throws<ArgumentException>(() => store.Branch(id, rows[2].Sequence));
        store.Compact(id, rows[3].Sequence, new("user", "complete"));
        Assert.Equal(["complete", "done"], store.ActiveMessages(id).Select(x => x.Content));
    }

    [Fact]
    public void Search_is_literal_multilingual_and_respects_archive_and_deletion()
    {
        using var store = new SessionStore(Database);
        var session = store.Create("Search test");
        var turn = store.Append(session.Id, new("user", "A cafÉ in 東京 日本語 and file \"b\".md plus %_ a + b"));
        foreach (string query in new[] { "fé", "afé", "東京", "日本語", "\"b\"", "%_", "a + b", "FILE" })
        {
            var match = Assert.Single(store.Search(query));
            Assert.Equal(turn.Sequence, match.Sequence);
            Assert.Contains(query, match.Snippet, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Null(Assert.Single(store.Search("Search")).Sequence);
        Assert.Empty(store.Search("a OR b"));
        Assert.Empty(store.Search("' or 1=1 --"));
        store.Archive(session.Id, true);
        Assert.Empty(store.List());
        Assert.Single(store.List(archived: true));
        Assert.Empty(store.Search("file"));
        Assert.Single(store.Search("file", includeArchived: true));
        store.Archive(session.Id, false);
        store.Delete(session.Id);
        Assert.Empty(store.Search("file"));
    }

    [Fact]
    public void Search_ranks_turns_before_limiting_and_only_uses_the_title_when_no_turn_matches()
    {
        using var store = new SessionStore(Database);
        var imported = store.ImportManyJson("""
            [
              {"title":"Example","started_at":10,"messages":[{"role":"user","content":"example 1","timestamp":11},
                                                           {"role":"assistant","content":"example 2","timestamp":12}]},
              {"title":"Example title","started_at":5,"messages":[]},
              {"title":"Example archive","archived":true,"started_at":20,"messages":[]}
            ]
            """);
        using var separate = new SessionStore(Database, "other");
        separate.Append(separate.Create("example").Id, new("user", "example private"));
        foreach (string query in new[] { "ex", "example" })
        {
            Assert.Equal(["example 2", "example 1", "Example title"], store.Search(query).Select(hit => hit.Snippet));
            Assert.Equal(imported[0].Id, Assert.Single(store.Search(query, limit: 1)).Session.Id);
            Assert.Equal(imported[2].Id, Assert.Single(store.Search(query, includeArchived: true, limit: 1)).Session.Id);
        }
    }

    [Fact]
    public async Task Concurrent_instances_commit_each_batch_as_a_contiguous_unit()
    {
        using var first = new SessionStore(Database);
        using var second = new SessionStore(Database);
        var id = first.Create().Id;
        Task Send(SessionStore handle, string label) => Task.Run(() =>
        {
            for (int i = 0; i < 10; i++)
            {
                string text = $"{label}-{i}";
                handle.AppendBatch(id, [new("user", text), new("assistant", text)]);
                handle.AddUsage(id, 1, 2);
            }
        }, TestContext.Current.CancellationToken);

        await Task.WhenAll(Send(first, "one"), Send(second, "two"));
        var result = first.Messages(id);
        Assert.Equal(40, result.Count);
        foreach (var pair in result.Chunk(2))
            Assert.Equal(pair[0].Content, pair[1].Content);
        Assert.Equal(20, second.Get(id)!.InputTokens);
        Assert.Equal(20, first.Usage().Requests);
        Assert.Equal(new TokenUsage(20, 40), second.Usage().Totals);
        Assert.Equal(40, second.Get(id)!.OutputTokens);
    }

    [Fact]
    public void Refuses_to_initialize_over_a_foreign_database()
    {
        using (var sqlite = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            sqlite.Open();
            using var command = sqlite.CreateCommand();
            command.CommandText = "CREATE TABLE sessions (id TEXT PRIMARY KEY);";
            command.ExecuteNonQuery();
        }
        byte[] before = File.ReadAllBytes(Database);
        Assert.Throws<InvalidDataException>(() => new SessionStore(Database));
        Assert.Equal(before, File.ReadAllBytes(Database));
    }
}

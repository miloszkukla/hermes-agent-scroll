using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class MessageReactionTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("HermesReactions-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Database => Path.Combine(_home.FullName, "conversations.db");
    private SessionStore Open(string profile = "work") => new(Database, profile);
    public void Dispose() => _home.Delete(true);

    private static MessageReaction Read(SessionStore store, string id, ChatMessage row) =>
        Assert.Single(store.ReadReactions(id, [row])).Value;

    private void Sql(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={Database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void PreferenceStartsOffAndDisablingItKeepsEarlierBadgesButRevokesOldPickers()
    {
        using var store = Open();
        using var peer = Open();
        string id = store.Create().Id;
        var ask = store.Append(id, new("user", "question"));
        var off = Read(store, id, ask);
        Assert.False(store.ReadReactionMode().Enabled);
        Assert.False(off.CanChange);
        Assert.Throws<InvalidOperationException>(() => store.SetReaction(off, "👍"));
        var initial = store.ReadReactionMode();
        store.SetReactionMode(initial, true);
        Assert.True(peer.ReadReactionMode().Enabled);
        var selected = store.SetReaction(Read(store, id, ask), "👍");
        var mode = peer.SetReactionMode(peer.ReadReactionMode(), false);
        var hidden = Read(store, id, ask);
        Assert.False(hidden.CanChange);
        Assert.Equal("👍", hidden.Emoji);
        Assert.Throws<InvalidOperationException>(() => store.SetReactionMode(initial, true));
        Assert.Throws<InvalidOperationException>(() => store.SetReaction(selected, null));
        peer.SetReactionMode(mode, true);
        Assert.Throws<InvalidOperationException>(() => store.SetReaction(selected, "😂"));
        Assert.Null(store.SetReaction(Read(store, id, ask), null).Emoji);
    }

    [Fact]
    public void EqualRowsKeepSeparateChoicesAndNothingAppearsInHistoryReplayOrPortableExports()
    {
        using var store = Open();
        store.SetReactionMode(store.ReadReactionMode(), true);
        string id = store.Create().Id;
        var rows = store.AppendBatch(id, [new("user", "repeat"), new("assistant", "repeat"),
            new("user", "repeat"), new("assistant", "repeat")]);
        var before = store.Get(id);
        string export = store.ExportJson(id), markdown = store.ExportMarkdown(id);
        string replay = JsonSerializer.Serialize(store.ActiveMessages(id));
        foreach (var emoji in new[] { "❤️", "👍", "👎", "😂", "‼️", "❓" })
            Assert.Equal(emoji, store.SetReaction(Read(store, id, rows[1]), emoji).Emoji);
        store.SetReaction(Read(store, id, rows[2]), "👎");
        var page = store.ReadReactions(id, rows);
        Assert.Equal(4, page.Count);
        Assert.Null(page[rows[0].Sequence].Emoji);
        Assert.Equal("❓", page[rows[1].Sequence].Emoji);
        Assert.Equal("👎", page[rows[2].Sequence].Emoji);
        Assert.Null(page[rows[3].Sequence].Emoji);
        Assert.Equal(before, store.Get(id));
        Assert.Equal(export, store.ExportJson(id));
        Assert.Equal(markdown, store.ExportMarkdown(id));
        Assert.Equal(replay, JsonSerializer.Serialize(store.ActiveMessages(id)));
        Assert.Empty(store.ReadReactions(id, store.ActiveMessages(id)));
        Assert.Throws<ArgumentException>(() => store.SetReaction(page[rows[0].Sequence], "other"));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.ReadReactions(id, Enumerable.Repeat(rows[0], 513).ToArray()));
        foreach (var copy in new[] { store.ImportJson(export), store.Branch(id) })
        {
            var history = store.HistoryPage(copy.Id, token: Token)!;
            var fresh = store.ReadReactions(copy.Id, history.Messages);
            Assert.Equal(4, fresh.Count);
            Assert.All(fresh.Values, reaction => Assert.Null(reaction.Emoji));
        }
    }

    [Fact]
    public void TwoWritersUseIdempotentDesiredChoicesAndDetectInterveningClear()
    {
        using var store = Open();
        using var peer = Open();
        string id = store.Create().Id;
        store.SetReactionMode(store.ReadReactionMode(), true);
        var answer = store.Append(id, new("assistant", "answer"));
        var original = Read(store, id, answer);
        var current = Read(peer, id, peer.Message(id, answer.Sequence)!);
        var first = store.SetReaction(original, "❤️");
        var change = store.ChangeMarker();
        Assert.Equal("❤️", peer.SetReaction(current, "❤️").Emoji);
        Assert.Equal(change, store.ChangeMarker());
        Assert.Throws<InvalidOperationException>(() => peer.SetReaction(current, "👎"));
        store.SetReaction(first, null);
        Assert.Throws<InvalidOperationException>(() => peer.SetReaction(current, "👍"));
        Assert.Null(store.SetReaction(first, null).Emoji);
        var second = store.SetReaction(Read(store, id, answer), "❤️");
        Assert.Throws<InvalidOperationException>(() => store.SetReaction(first, null));
        Assert.Equal("👍", store.SetReaction(second, "👍").Emoji);
    }

    [Fact]
    public async Task SimultaneousDifferentChoicesDoNotOverwriteEachOther()
    {
        using var first = Open();
        using var second = Open();
        string id = first.Create().Id;
        first.SetReactionMode(first.ReadReactionMode(), true);
        var saved = first.Append(id, new("assistant", "reply"));
        var a = Read(first, id, saved);
        var b = Read(second, id, second.Message(id, saved.Sequence)!);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<string?> Attempt(SessionStore store, MessageReaction expected, string emoji)
        {
            await start.Task.WaitAsync(Token);
            try { return store.SetReaction(expected, emoji).Emoji; }
            catch (InvalidOperationException ex) when (ex.Message.Contains("reaction changed", StringComparison.Ordinal))
            {
                return null;
            }
        }

        var one = Attempt(first, a, "👍");
        var two = Attempt(second, b, "👎");
        start.SetResult();
        var results = await Task.WhenAll(one, two);
        var winner = Assert.Single(results, result => result != null);
        Assert.Equal(winner, Read(first, id, saved).Emoji);
        Assert.Equal(winner, Read(second, id, second.Message(id, saved.Sequence)!).Emoji);
    }

    [Fact]
    public void IdenticalCopiedDatabasesAndForeignHandlesCannotUseAnotherHandlesRowsOrPermits()
    {
        string id;
        using (var seed = Open())
        {
            id = seed.Create().Id;
            seed.Append(id, new("assistant", "private"));
            seed.SetReactionMode(seed.ReadReactionMode(), true);
        }
        string path = Database + ".copy";
        File.Copy(Database, path);
        using var one = Open();
        using var two = new SessionStore(path, "work");
        using var foreign = Open("other");
        var row = Assert.Single(one.HistoryPage(id, token: Token)!.Messages);
        var same = Assert.Single(two.HistoryPage(id, token: Token)!.Messages);
        Assert.Equal(row, same);
        var permit = Read(one, id, row);
        Assert.Empty(one.ReadReactions(id, [row with { }]));
        Assert.Empty(one.ReadReactions(one.Create().Id, [row]));
        Assert.False(foreign.ReadReactionMode().Enabled);
        foreach (var other in new[] { two, foreign })
        {
            Assert.Empty(other.ReadReactions(id, [row]));
            Assert.Throws<InvalidOperationException>(() => other.SetReaction(permit, "😂"));
            Assert.Throws<InvalidOperationException>(() => other.SetReactionMode(one.ReadReactionMode(), true));
        }
        Assert.Equal("😂", two.SetReaction(Read(two, id, same), "😂").Emoji);
        Assert.Null(Read(one, id, row).Emoji);
    }

    [Fact]
    public void ReactionsSurvivePagingCompactionRestartAndUnrelatedWritesButNotRowReplacement()
    {
        long sequence;
        string id;
        using (var first = Open())
        {
            first.SetReactionMode(first.ReadReactionMode(), true);
            id = first.Create().Id;
            var rows = first.AppendBatch(id, [new("user", "question"), new("assistant", new string('a', 750))]);
            sequence = rows[1].Sequence;
            var original = Read(first, id, rows[1]);
            first.Compact(id, sequence, new("user", "hidden summary"));
            first.Append(id, new("user", "later"));
            first.SaveDraft(id, "typing");
            first.SetReaction(original, "‼️");
        }
        using var store = Open();
        var later = store.HistoryPage(id, limit: 1, token: Token)!;
        var older = store.HistoryPage(id, beforeSequence: later.FirstSequence, limit: 1, token: Token)!;
        Assert.Equal("‼️", Read(store, id, Assert.Single(older.Messages)).Emoji);
        var preview = store.HistoryAround(id, sequence, maxBytes: 128, token: Token)!;
        Assert.Contains(sequence, preview.PreviewSequences);
        Assert.Empty(store.ReadReactions(id, preview.Messages));
        var exact = store.Message(id, sequence)!;
        var previously = Read(store, id, exact);
        Assert.Equal("‼️", previously.Emoji);
        Sql($"UPDATE messages SET content='replacement' WHERE id={sequence}");
        Assert.Empty(store.ReadReactions(id, [exact]));
        Assert.Throws<InvalidOperationException>(() => store.SetReaction(previously, "😂"));
        Assert.Null(Read(store, id, store.Message(id, sequence)!).Emoji);
    }

    [Fact]
    public void SharedInterruptedToolAndAutomaticRowsHaveNoPickerAndDeletionCascades()
    {
        using var store = Open();
        store.SetReactionMode(store.ReadReactionMode(), true);
        var api = store.Create(apiManaged: true).Id;
        var shared = store.Append(api, new("assistant", "public"));
        Assert.Empty(store.ReadReactions(api, [shared]));
        string id = store.Create().Id;
        var rows = store.AppendBatch(id, [new("system", "system"), new("developer", "developer"),
            new("assistant", "partial", IsError: true), new("assistant", "calling", [new("a", "probe", "{}")]),
            new("tool", "done", ToolCallId: "a"), new("user", "[Starting your standing goal]"),
            new("assistant", "final")]);
        var answer = Assert.Single(store.ReadReactions(id, rows)).Value;
        Assert.Equal(rows[^1].Sequence, answer.Sequence);
        store.SetReaction(answer, "👍");
        store.Archive(id, true);
        var archived = Read(store, id, rows[^1]);
        Assert.Equal("👍", archived.Emoji);
        Assert.False(archived.CanChange);
        Assert.Throws<InvalidOperationException>(() => store.SetReaction(answer, "😂"));
        store.Archive(id, false);
        Sql($"INSERT INTO api_managed(session_id) VALUES('{id}')");
        Assert.Empty(store.ReadReactions(id, rows));
        Sql($"DELETE FROM api_managed WHERE session_id='{id}'");
        Assert.Null(Read(store, id, rows[^1]).Emoji);
        var chosen = store.SetReaction(Read(store, id, rows[^1]), "❓");
        store.Delete(id);
        Assert.Throws<InvalidOperationException>(() => store.SetReaction(chosen, null));
        Sql("CREATE TABLE counts(n INTEGER CHECK(n=0)); INSERT INTO counts SELECT COUNT(*) FROM message_reactions;");
    }
}

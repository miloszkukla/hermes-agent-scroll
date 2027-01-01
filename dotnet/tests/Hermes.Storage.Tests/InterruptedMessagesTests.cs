using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class PrivateSessionTests
{
    private (string Id, long Boundary) InterruptedHistory()
    {
        var source = _store.Create("History", apiManaged: true);
        var original = _store.AppendBatch(source.Id, [new("user", "before"), new("assistant", "first answer")]);
        var lost = _store.AppendBatch(source.Id, [
            new("user", "lost prompt", Attachments: [new("file", "text/plain", "Zm9v")]),
            new("assistant", "interim", [new ToolCall("once", "write_file", "{}")]),
            new("tool", "saved already", ToolCallId: "once", ToolName: "write_file")
        ]);
        var match = _store.CloseApiExecution(source.Id, null, source.CreatedAt.UtcTicks, 1, new string('A', 64),
            original[^1].Sequence, null, lost[0].Sequence, m => m.Content == "lost prompt",
            new Dictionary<long, string> { [lost[0].Sequence] = "first" }, recoveryOnly: false);
        Assert.Equal("interrupted", match!.Outcome);
        var later = _store.AppendBatch(source.Id, [new("user", "later"), new("assistant", "second answer")]);
        return (source.Id, later[0].Sequence);
    }

    private void CheckInterruptedPrefix(string session)
    {
        var visible = _store.Messages(session);
        Assert.Equal(["before", "first answer", "lost prompt", "interim", "saved already", "later"],
            visible.Select(row => row.Content));
        Assert.Equal("Zm9v", Assert.Single(visible[2].Attachments!).DataBase64);
        Assert.Equal("once", visible[4].ToolCallId);
        Assert.Equal(visible[2].Sequence, Assert.Single(_peer.InterruptedRows(session)));
        Assert.Equal(["before", "first answer", "later"], _peer.ActiveMessages(session).Select(m => m.Content));
    }

    [Fact]
    public void CompactedPartialAndLegacyBranchesKeepInterruptedRowsInertAcrossFreshIds()
    {
        var (id, boundary) = InterruptedHistory();
        var last = _store.Messages(id)[^1];
        _store.Compact(id, last.Sequence, new("user", "later summary"));
        var copy = _store.BranchApi(id, null, "partial", boundary);
        CheckInterruptedPrefix(copy.Id);
        var privateCopy = _peer.Branch(copy.Id);
        CheckInterruptedPrefix(privateCopy.Id);
        CheckInterruptedPrefix(_store.BranchPrivate(privateCopy.Id, null, "another").Id);
        CheckInterruptedPrefix(_peer.Branch(id, boundary).Id);
        var before = _store.BranchBefore(id, boundary);
        Assert.Equal(["before", "first answer"], _peer.ActiveMessages(before.Id).Select(row => row.Content));
        Assert.Single(_peer.InterruptedRows(before.Id));
        Assert.Equal(2, _peer.PromptHistory(privateCopy.Id, token: Token).Total);
        Assert.Equal(["before", "first answer", "later"],
            _store.ReadSideQuestion(privateCopy.Id, token: Token).Messages.Select(row => row.Content));
        Assert.Equal("later summary", Assert.Single(_store.ActiveMessages(id)).Content);
        Assert.Empty(_store.InterruptedRows(id, [boundary]));
    }

    [Fact]
    public void JsonRoundTripPreservesInactiveContentWithoutRestoringExecutionAuthority()
    {
        var (id, _) = InterruptedHistory();
        var encoded = _store.ExportJson(id);
        var original = JsonNode.Parse(encoded)!["messages"]!.AsArray();
        Assert.Equal("start", original[2]!["_hermes_dotnet_interruption"]!.GetValue<string>());
        Assert.Equal("continued", original[4]!["_hermes_dotnet_interruption"]!.GetValue<string>());
        Assert.DoesNotContain(new string('A', 64), encoded);
        var imported = _peer.ImportJson(encoded);
        Assert.False(imported.ApiManaged);
        Assert.Equal(["before", "first answer", "later", "second answer"], _store.ActiveMessages(imported.Id).Select(m => m.Content));
        var again = JsonNode.Parse(_store.ExportJson(imported.Id))!["messages"]!.AsArray();
        Assert.True(JsonNode.DeepEquals(original, again));
        CheckInterruptedPrefix(_store.Branch(imported.Id, _store.Messages(imported.Id)[^2].Sequence).Id);
        var marker = Assert.Single(_store.InterruptedRows(imported.Id));
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = $"UPDATE messages SET active=1 WHERE id={marker}";
        Assert.Throws<SqliteException>(() => command.ExecuteNonQuery());
        Assert.DoesNotContain(_peer.ActiveMessages(imported.Id), row => row.Sequence == marker);
    }

    [Theory]
    [InlineData("active", true)]
    [InlineData("compacted", false)]
    [InlineData("_compressed_summary", true)]
    [InlineData("display_kind", "hidden")]
    [InlineData("role", "assistant")]
    [InlineData("_hermes_dotnet_interruption", "execute")]
    public void ReactivatedOrMisplacedInterruptionRefusesTheWholeImport(string field, object value)
    {
        var (id, _) = InterruptedHistory();
        var json = JsonNode.Parse(_store.ExportJson(id))!;
        json["messages"]![2]![field] = JsonSerializer.SerializeToNode(value);
        int before = _store.List().Count;
        Assert.Throws<InvalidDataException>(() => _store.ImportJson(json.ToJsonString()));
        Assert.Equal(before, _peer.List().Count);
    }

    [Fact]
    public void ExactCompletedTailIsPreservedByteForByteAndCannotAcquireAnInterruptionMarker()
    {
        var source = _store.Create(apiManaged: true);
        var rows = _store.AppendBatch(source.Id, [new("user", "exact"), new("assistant", "saved answer")]);
        var before = _store.ExportJson(source.Id);
        var proof = _store.CloseApiExecution(source.Id, null, source.CreatedAt.UtcTicks, 1, new string('A', 64),
            0, null, rows[0].Sequence, m => m.Content == "exact", new Dictionary<long, string>(), false);
        Assert.Equal("completed", proof!.Outcome);
        Assert.Empty(_peer.InterruptedRows(source.Id));
        Assert.Equal(before, _peer.ExportJson(source.Id));
        Assert.Equal(rows, _peer.ActiveMessages(source.Id));
    }
}

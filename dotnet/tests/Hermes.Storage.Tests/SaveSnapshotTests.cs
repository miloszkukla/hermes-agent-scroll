using System.Text;
using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class SaveSnapshotTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesSave-");
    private readonly SessionStore _store;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Database => Path.Combine(_root.FullName, "conversations.db");

    public SaveSnapshotTests() => _store = new SessionStore(Database);

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    [Theory]
    [InlineData("md")]
    [InlineData("json")]
    [InlineData("html")]
    public void SnapshotShowsVisibleHumanConversationAcrossCompactionWithoutPrivatePayloads(string format)
    {
        var file = new ChatAttachment("private-name.txt", "text/plain", "cHJpdmF0ZSBmaWxl");
        string id = _store.Create("private-title", "/private-project", "private-model").Id;
        var rows = _store.AppendBatch(id, [
            new("system", "private-policy"), new("developer", "private-developer"),
            new("user", "question" + AttachedContext.Marker + "private-expanded", Attachments: [file]),
            new("assistant", "Checking.", [new("private-id", "private-tool", "private-arguments")], Reasoning: "private-reasoning"),
            new("tool", "private-result", ToolCallId: "private-id", ToolName: "private-tool", Attachments: [file]),
            new("assistant", "answer", Attachments: [file]),
            new("user", "[CONTEXT SUMMARY]: private-legacy"), new("user", "", Attachments: [file]),
            new("user", "latest\r\n\r\n--- Attached Context ---\r\nprivate-windows"),
            new("user", "old\n--- Attached Context ---\r\nprivate-legacy-attachment"),
            new("assistant", "private-partial", IsError: true), new("assistant", "private-receipt", ToolCallId: "call")
        ]);
        _store.Compact(id, rows[5].Sequence, new("user", "private-handoff"));
        _store.SaveDraft(id, "private-draft");
        _store.EnqueueInput(id, "private-queued", [file]);
        var marker = _store.ChangeMarker();

        var snapshot = _store.ReadForSave(id, Token);
        Assert.Equal(["question", "Checking.", "answer", "", "latest", "old"], snapshot.Messages.Select(m => m.Text));
        Assert.Equal(4, snapshot.AttachmentCount);
        Assert.Equal(1, snapshot.ToolCount);
        Assert.Throws<NotSupportedException>(() => ((IList<SavedMessage>)snapshot.Messages).Clear());
        var document = new SaveDocument(snapshot, format, false, [], Token);
        Assert.Equal(Encoding.UTF8.GetByteCount(document.Content), document.ByteCount);
        Assert.DoesNotContain("private-", document.Content);
        Assert.DoesNotContain(file.DataBase64, document.Content);
        Assert.DoesNotContain(id, document.Content);
        Assert.Contains("question", document.Content);
        Assert.Contains("answer", document.Content);
        Assert.Contains("latest", document.Content);
        Assert.Contains("4 attachments and 1 tool call.", document.Omissions);
        if (format != "json")
        {
            Assert.Contains("[1 attachment omitted]", document.Content);
            Assert.Contains("[1 tool call omitted]", document.Content);
        }
        Assert.Equal(marker, _store.ChangeMarker());
        Assert.Equal("private-draft", _store.Get(id)!.Draft);
        Assert.Single(_store.QueuedInputs(id));
        if (format != "json") return;
        using var json = JsonDocument.Parse(document.Content);
        var messages = json.RootElement.GetProperty("messages");
        Assert.Equal(snapshot.Messages.Count, messages.GetArrayLength());
        Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
        Assert.Equal(1, messages[1].GetProperty("omitted_tool_calls").GetInt32());
        Assert.False(messages[1].TryGetProperty("tool_calls", out _));
    }

    [Theory]
    [InlineData("before<ThiNKing>private</thinking>after", "beforeafter")]
    [InlineData("before<think channel=\"internal\">private</think>after", "beforeafter")]
    [InlineData("before<reasoning note='</reasoning>'>private</reasoning >after", "beforeafter")]
    [InlineData("before<mm:THINK  >private</mm:think>after", "beforeafter")]
    [InlineData("before<think note='incomplete>private</think>hidden", "before")]
    [InlineData("before<thinking \nprivate", "before")]
    [InlineData("before `<thinking type='literal'>sample</thinking>`", "before `<thinking type='literal'>sample</thinking>`")]
    [InlineData("before <think> private", "before ")]
    [InlineData("before<thought>private</think>still private", "before")]
    [InlineData("before<reasoning>private</rea", "before")]
    [InlineData("before<reasoning_scratchpad>private<think>nested</think>tail</REASONING_SCRATCHPAD>after", "beforeafter")]
    [InlineData("<思考>a</思考><反思>b</反思><推理>c</推理><推敲>d</推敲><mm:think>e</mm:think>done", "done")]
    [InlineData("'<think>quoted</think>'<think>private</think>", "'<think>quoted</think>'")]
    [InlineData("\"<thought>literal</thought>\"<thought>private</thought>", "\"<thought>literal</thought>\"")]
    [InlineData("> <reasoning>quote</reasoning>\r\n<think>private</think>ok", "> <reasoning>quote</reasoning>\r\nok")]
    [InlineData("~~~xml\n<think>example</think>\n~~~\n<think>private</think>ok", "~~~xml\n<think>example</think>\n~~~\nok")]
    [InlineData("Escaped \\<think>example\\</think>. <think>private</think>", "Escaped \\<think>example\\</think>. ")]
    [InlineData("Plain <thoughtful>literal</thoughtful> and x < y", "Plain <thoughtful>literal</thoughtful> and x < y")]
    public void SaveFiltersOnlyUnquotedAssistantBlocksAndIsolatesReplies(string input, string visible)
    {
        string id = _store.ImportJson(JsonSerializer.Serialize(new[]
        {
            new { role = "user", content = input },
            new { role = "assistant", content = input },
            new { role = "assistant", content = "next answer" }
        })).Id;
        var snapshot = _store.ReadForSave(id, Token);
        Assert.Equal([input, visible, "next answer"], snapshot.Messages.Select(m => m.Text));
    }

    [Fact]
    public void SaveFiltersTagsAcrossBoundariesAndDropsDeeplyNestedTails()
    {
        const int boundary = 16 * 1024;
        string start = new string('a', boundary - 3);
        string body = start + "<think>" + new string('z', boundary - 8) + "</think>visible";
        string nested = "safe" + string.Concat(Enumerable.Repeat("<think>", 33)) + "hidden" +
                        string.Concat(Enumerable.Repeat("</think>", 33)) + "untrusted";
        string id = _store.Create().Id;
        _store.AppendBatch(id, [new("assistant", body), new("assistant", nested)]);
        var snapshot = _store.ReadForSave(id, Token);
        Assert.Equal([start + "visible", "safe"], snapshot.Messages.Select(m => m.Text));
    }

    [Fact]
    public void SaveDocumentCountsSingleAttachmentsAndMultipleToolCalls()
    {
        string id = _store.Create().Id;
        _store.AppendBatch(id, [
            new("user", "", Attachments: [new("example.txt", "text/plain", "eA==")]),
            new("assistant", "", [new("a", "inspect", "{}"), new("b", "inspect", "{}")])
        ]);
        var document = new SaveDocument(_store.ReadForSave(id, Token), "md", false, [], Token);
        Assert.Contains("1 attachment and 2 tool calls.", document.Omissions);
        Assert.Contains("[1 attachment omitted]", document.Content);
        Assert.Contains("[2 tool calls omitted]", document.Content);
    }

    [Fact]
    public void SnapshotScopesTheSessionProfileAndRefusesEmptyOrApiOwnedHistory()
    {
        string api = _store.Create(apiManaged: true).Id;
        _store.Append(api, new("user", "shared"));
        Assert.Throws<KeyNotFoundException>(() => _store.ReadForSave(api, Token));
        string id = _store.Create().Id;
        _store.Append(id, new("system", "private"));
        Assert.Throws<InvalidOperationException>(() => _store.ReadForSave(id, Token));
        _store.Append(id, new("user", "visible"));
        using var other = new SessionStore(Database, "other");
        Assert.Throws<KeyNotFoundException>(() => other.ReadForSave(id, Token));
        Assert.Throws<OperationCanceledException>(() => _store.ReadForSave(id, new(true)));
        Assert.Single(_store.ReadForSave(id, Token).Messages);
    }

    [Fact]
    public void SaveReadsCommittedRowsEvenWhileASecondConnectionIsEditingTheSameTail()
    {
        string id = _store.Create().Id;
        var row = _store.Append(id, new("user", "original"));
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var edit = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = edit;
        command.CommandText = "UPDATE messages SET content='edited' WHERE id=$id";
        command.Parameters.AddWithValue("$id", row.Sequence);
        Assert.Equal(1, command.ExecuteNonQuery());
        var snapshot = _store.ReadForSave(id, Token);
        Assert.Equal("original", Assert.Single(snapshot.Messages).Text);
        edit.Commit();
        bool moved = false;
        Assert.Throws<InvalidOperationException>(() => _store.PublishSave(snapshot, () => moved = true, Token));
        Assert.False(moved);
        Assert.Equal("edited", Assert.Single(_store.ReadForSave(id, Token).Messages).Text);
    }

    [Fact]
    public void SavePermitIsOneTimeAndBoundToTheReadingStore()
    {
        string id = _store.Create().Id;
        _store.Append(id, new("user", "visible"));
        var snapshot = _store.ReadForSave(id, Token);
        using var other = new SessionStore(Database);
        int moves = 0;
        Assert.Throws<InvalidOperationException>(() => other.PublishSave(snapshot, () => moves++, Token));
        Assert.Throws<OperationCanceledException>(() => _store.PublishSave(snapshot, () => moves++, new(true)));
        _store.PublishSave(snapshot, () => moves++, Token);
        Assert.Throws<InvalidOperationException>(() => _store.PublishSave(snapshot, () => moves++, Token));
        Assert.Equal(1, moves);
    }

    [Fact]
    public void OversizeChatIsRefusedIntactWithoutReadingLargeToolOutputs()
    {
        string id = _store.Create().Id;
        var big = new string('x', 4 * 1024 * 1024);
        _store.AppendBatch(id, [new("user", "visible"), new("tool", big, ToolName: "read_file")]);
        Assert.Equal("visible", Assert.Single(_store.ReadForSave(id, Token).Messages).Text);
        _store.Append(id, new("assistant", big));
        Assert.Throws<InvalidDataException>(() => _store.ReadForSave(id, Token));
    }

    [Fact]
    public void OversizeRenderedOutputAndMultibyteSourceAreCheckedInBytes()
    {
        string id = _store.Create().Id;
        _store.Append(id, new("user", new string('<', 2200000)));
        var snapshot = _store.ReadForSave(id, Token);
        Assert.Throws<InvalidDataException>(() => new SaveDocument(snapshot, "html", false, [], Token));
        Assert.Throws<InvalidDataException>(() => new SaveDocument(snapshot, "json", false, [], Token));
        Assert.True(new SaveDocument(snapshot, "md", false, [], Token).ByteCount < 2300000);
        _store.Append(id, new("user", new string('漢', 700000)));
        Assert.Throws<InvalidDataException>(() => _store.ReadForSave(id, Token));
    }

    [Theory]
    [InlineData("attachments", "{broken")]
    [InlineData("tool_calls", "{\"private\":\"bad\"}")]
    public void InvalidMetadataCannotMasqueradeAsEmptyArrays(string column, string payload)
    {
        string id = _store.Create().Id;
        _store.Append(id, new("assistant", "visible"));
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = $"UPDATE messages SET {column}=$payload";
        command.Parameters.AddWithValue("$payload", payload);
        Assert.Equal(1, command.ExecuteNonQuery());
        var error = Assert.Throws<InvalidDataException>(() => _store.ReadForSave(id, Token));
        Assert.DoesNotContain("private", error.Message);
    }

    [Fact]
    public void MalformedTextFailsWithoutDisplayingRawBytes()
    {
        string id = _store.Create().Id;
        _store.Append(id, new("user", "visible"));
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE messages SET content=CAST(X'666F6FFF' AS TEXT)";
        Assert.Equal(1, command.ExecuteNonQuery());
        var error = Assert.Throws<InvalidDataException>(() => _store.ReadForSave(id, Token));
        Assert.DoesNotContain("FF", error.Message);
        Assert.DoesNotContain("foo", error.Message);
    }

    [Fact]
    public void RowLimitIsEnforcedWithoutTruncatingHistory()
    {
        string id = _store.Create().Id;
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<10001)
            INSERT INTO messages(session_id,role,content,timestamp,is_error,active,visible)
            SELECT $id,'user','visible',1,0,1,1 FROM n
            """;
        command.Parameters.AddWithValue("$id", id);
        Assert.Equal(10001, command.ExecuteNonQuery());
        Assert.Throws<InvalidDataException>(() => _store.ReadForSave(id, Token));
    }
}

using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class PortabilityTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-import-");
    private string Database => Path.Combine(_home.FullName, "conversations.db");
    private string Source => Path.Combine(_home.FullName, "state.db");
    public void Dispose() => _home.Delete(true);

    [Fact]
    public void A_native_snapshot_round_trips_tool_calls_attachment_bytes_compaction_and_timestamps()
    {
        using var store = new SessionStore(Database);
        string id = store.Create("A test", "/trusted", "model").Id;
        store.Pin(id, true);
        store.SaveDraft(id, "not part of the transcript");
        store.AddUsage(id, 20, 42);
        var original = store.AppendBatch(id, [
            new("system", "native instructions"),
            new("user", "question", Attachments: [new("input.md", "text/plain", "aGVsbG8=")]),
            new("assistant", "", [new("call", "read_file", """{"path":"in.md"}""")], Reasoning: "find input"),
            new("tool", "missing", ToolCallId: "call", ToolName: "read_file", IsError: true),
            new("assistant", "answer"),
            new("user", "please continue")
        ]);
        store.Compact(id, original[4].Sequence, new("user", "handoff"), original[1].Sequence);

        string json = store.ExportJson(id);
        var wire = JsonElement.Parse(json);
        Assert.Equal("read_file", wire.GetProperty("messages")[2].GetProperty("tool_calls")[0]
            .GetProperty("function").GetProperty("name").GetString());
        Assert.DoesNotContain("not part of the transcript", json);
        var copy = store.ImportJson(json);
        Assert.NotEqual(id, copy.Id);
        Assert.True(copy.Pinned);
        Assert.Null(copy.Workspace);
        Assert.Equal("/trusted", store.ImportJson(json, restoreWorkspace: true).Workspace);
        Assert.Equal("A test", copy.Title);
        Assert.Equal("model", copy.Model);
        Assert.Equal(20, copy.InputTokens);
        Assert.Equal(42, copy.OutputTokens);
        var rows = store.Messages(copy.Id);
        Assert.Equal(original.Skip(1).Select(m => m.Content), rows.Select(m => m.Content));
        Assert.Equal(original.Skip(1).Select(m => m.Timestamp), rows.Select(m => m.Timestamp));
        Assert.Equal(original[1].Attachments, rows[0].Attachments);
        Assert.Equal(original[2].ToolCalls, rows[1].ToolCalls);
        Assert.Equal(original[2].Reasoning, rows[1].Reasoning);
        Assert.True(rows[2].IsError);
        Assert.Equal("call", rows[2].ToolCallId);
        Assert.Equal(["question", "handoff", "please continue"], store.ActiveMessages(copy.Id).Select(x => x.Content));
        var again = store.ImportJson(store.ExportJson(copy.Id));
        Assert.Equal(rows.Select(x => x.Content), store.Messages(again.Id).Select(x => x.Content));
        Assert.Equal(["question", "handoff", "please continue"], store.ActiveMessages(again.Id).Select(x => x.Content));
    }

    [Fact]
    public void A_local_policy_is_attached_once_and_copied_on_edit_or_branch_without_renumbering()
    {
        using var store = new SessionStore(Database);
        var session = store.ImportJson("""
            [
                {"role":"system","content":"foreign policy"},
                {"role":"developer","content":"foreign instructions"},
                {"role":"user","content":"first"},
                {"role":"assistant","content":"reply"},
                {"role":"user","content":"second"}
            ]
            """);
        var before = store.Messages(session.Id);
        store.EnsureSystemPrompt(session.Id, "our policy");
        store.EnsureSystemPrompt(session.Id, "different");
        var replay = store.ActiveMessages(session.Id);
        Assert.Equal("our policy", replay[0].Content);
        Assert.Equal(0, replay[0].Sequence);
        Assert.Equal(before, replay.Skip(1));
        Assert.Equal(before, store.Messages(session.Id));
        Assert.Empty(store.Search("policy"));
        Assert.DoesNotContain("foreign", store.ExportJson(session.Id));
        var branch = store.Branch(session.Id);
        var retry = store.BranchBefore(session.Id, before[0].Sequence);
        Assert.Equal(["our policy", "first", "reply", "second"], store.ActiveMessages(branch.Id).Select(x => x.Content));
        Assert.Equal("our policy", Assert.Single(store.ActiveMessages(retry.Id)).Content);
        Assert.Empty(store.Messages(retry.Id));
        store.Compact(session.Id, before[1].Sequence, new("user", "summary"));
        Assert.Equal(["our policy", "summary", "second"], store.ActiveMessages(session.Id).Select(x => x.Content));
    }

    [Fact]
    public void Json_lines_import_handles_out_of_order_branches_and_does_not_link_existing_ids()
    {
        using var store = new SessionStore(Database);
        string parent = store.Create("untouched").Id;
        var batch = store.ImportManyJson($$"""
            {"id":"child","parent_session_id":"root","title":"Child","messages":[{"role":"user","content":"first"}]}
            {"id":"root","title":"Parent","messages":[{"role":"assistant","content":"answer"}]}
            {"id":"other","parent_session_id":"{{parent}}","title":"Detached","messages":[]}
            """);
        Assert.Equal(3, batch.Count);
        Assert.Equal(batch[1].Id, batch[0].ParentId);
        Assert.Null(batch[2].ParentId);
        Assert.Equal(4, store.List().Count);
        var reexport = store.ImportManyJson($"[{store.ExportJson(batch[1].Id)},{store.ExportJson(batch[0].Id)}]");
        Assert.Equal(reexport[0].Id, reexport[1].ParentId);
    }

    [Fact]
    public void Full_legacy_exports_preserve_repeated_prompts_without_duplicate_carried_rows()
    {
        using var store = new SessionStore(Database);
        var imported = store.ImportJson("""
            {"messages":[
                {"role":"user","content":"original","active":0,"compacted":1,"message_uid":"first"},
                {"role":"user","content":"carried","active":0,"compacted":1,"message_uid":"second"},
                {"role":"user","content":"handoff","_compressed_summary":true},
                {"role":"user","content":"repeat","message_uid":"second"},
                {"role":"user","content":"repeat","message_uid":"third"}
            ]}
            """);
        Assert.Equal(["original", "repeat", "repeat"], store.Messages(imported.Id).Select(x => x.Content));
        Assert.Equal(["handoff", "repeat", "repeat"], store.ActiveMessages(imported.Id).Select(x => x.Content));
    }

    [Fact]
    public void Invalid_late_entries_in_a_batch_roll_back_every_session()
    {
        using var store = new SessionStore(Database);
        Assert.Throws<InvalidDataException>(() => store.ImportManyJson("""
            [{"id":"one","messages":[{"role":"user","content":"first"}]},
             {"id":"two","messages":[{"content":"missing role"}]}]
            """));
        Assert.Empty(store.List());
        Assert.Empty(store.Search("first"));
        Assert.Throws<InvalidDataException>(() => store.ImportJson("""
            [{"role":"user","attachments":[{"name":"bad","media_type":"image/png","data_base64":"!!!"}]}]
            """));
        Assert.Empty(store.List());
    }

    [Fact]
    public void Markdown_only_contains_the_readable_transcript_and_fences_nested_tool_code()
    {
        using var store = new SessionStore(Database);
        string id = store.Create("Project work").Id;
        store.AppendBatch(id, [
            new("system", "private instructions"),
            new("user", "question", Attachments: [new("input.md", "text/plain", "cHJpdmF0ZQ==")]),
            new("assistant", "reply", Reasoning: "internal reasoning"),
            new("tool", "```\ncode\n```", ToolName: "read_file")
        ]);
        string markdown = store.ExportMarkdown(id);
        Assert.Contains("Project work", markdown);
        Assert.Contains("question", markdown);
        Assert.Contains("input.md", markdown);
        Assert.Contains("reply", markdown);
        Assert.Contains("````text", markdown);
        Assert.Contains("code", markdown);
        Assert.DoesNotContain("private instructions", markdown);
        Assert.DoesNotContain("internal reasoning", markdown);
        Assert.DoesNotContain("cHJpdmF0ZQ==", markdown);
    }

    [Fact]
    public void Read_only_import_sees_a_live_wal_decodes_Hermes_structured_content_and_skips_undone_rows()
    {
        using var original = OpenSource();
        using var insert = original.CreateCommand();
        insert.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA wal_autocheckpoint=0;
            CREATE TABLE sessions(id TEXT PRIMARY KEY, title TEXT, cwd TEXT, model TEXT, started_at REAL,
                                  pinned INTEGER, archived INTEGER, hidden INTEGER, parent_session_id TEXT);
            CREATE TABLE messages(id INTEGER PRIMARY KEY, session_id TEXT, role TEXT, content TEXT,
                                  timestamp REAL, active INTEGER, compacted INTEGER, display_kind TEXT,
                                  message_uid TEXT, tool_calls TEXT);
            INSERT INTO sessions VALUES('p', 'Original', '/source', 'old', 1760000000.5, 1, 0, 0, NULL);
            INSERT INTO sessions VALUES('c', 'Branch', NULL, 'old', 1760000020, 0, 1, 0, 'p');
            INSERT INTO sessions VALUES('x', 'Hidden', NULL, NULL, 1760000030, 0, 0, 1, NULL);
            INSERT INTO messages VALUES(1, 'p', 'system', 'foreign prompt', 1, 1, 0, NULL, '1', NULL);
            INSERT INTO messages VALUES(2, 'p', 'user', 'removed', 2, 0, 0, NULL, '2', NULL);
            INSERT INTO messages VALUES(3, 'p', 'user', 'compacted', 3, 0, 1, NULL, '3', NULL);
            INSERT INTO messages VALUES(4, 'p', 'user', 'duplicate', 4, 0, 1, NULL, '4', NULL);
            INSERT INTO messages VALUES(5, 'p', 'user', $content, 4, 1, 0, NULL, '4', NULL);
            INSERT INTO messages VALUES(6, 'p', 'assistant', '', 5, 1, 0, NULL, '5',
                                        '[{"id":"call","function":{"name":"read_file","arguments":{"path":"a"}}}]');
            INSERT INTO messages VALUES(7, 'c', 'user', 'fork', 6, 1, 0, NULL, '6', NULL);
            """;
        insert.Parameters.AddWithValue("$content", "\0json:" + """
            [{"type":"text","text":"recognized"},
             {"type":"input_image","image_url":"data:image/png;base64,Ynll"},
             {"type":"image_url","image_url":{"url":"https://example.invalid/do-not-fetch"}}]
            """);
        insert.ExecuteNonQuery();
        Assert.True(File.Exists(Source + "-wal"));
        byte[] before = File.ReadAllBytes(Source);
        byte[] wal = File.ReadAllBytes(Source + "-wal");
        using var store = new SessionStore(Database);
        var imported = store.ImportHermes(Source);
        Assert.Equal(2, imported.Count);
        Assert.Equal(imported[0].Id, imported[1].ParentId);
        Assert.True(imported[0].Pinned);
        Assert.True(imported[1].Archived);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1760000000500), imported[0].CreatedAt);
        Assert.Null(imported[0].Workspace);
        var rows = store.Messages(imported[0].Id);
        Assert.Equal(3, rows.Count);
        Assert.Equal("compacted", rows[0].Content);
        Assert.Equal("recognized\n[External image omitted]", rows[1].Content);
        Assert.Equal("Ynll", Assert.Single(rows[1].Attachments!).DataBase64);
        Assert.Equal(new ToolCall("call", "read_file", """{"path":"a"}"""), Assert.Single(rows[2].ToolCalls!));
        Assert.Equal(rows.Skip(1).Select(m => m.Content), store.ActiveMessages(imported[0].Id).Select(m => m.Content));
        Assert.Empty(store.Search("removed"));
        Assert.Empty(store.Search("duplicate"));
        Assert.Single(store.Search("compacted"));
        Assert.Equal("Branch", Assert.Single(store.ImportHermes(Source, "c")).Title);
        Assert.Equal(before, File.ReadAllBytes(Source));
        Assert.Equal(wal, File.ReadAllBytes(Source + "-wal"));
    }

    [Fact]
    public void Old_state_db_with_minimal_columns_can_be_imported_and_invalid_sources_are_untouched()
    {
        using var store = new SessionStore(Database);
        Assert.Throws<FileNotFoundException>(() => store.ImportHermes(Source));
        Assert.False(File.Exists(Source));
        using var original = OpenSource();
        using var command = original.CreateCommand();
        command.CommandText = """
            CREATE TABLE sessions(id TEXT PRIMARY KEY, started_at REAL);
            INSERT INTO sessions VALUES('a', 1);
            """;
        command.ExecuteNonQuery();
        Assert.Throws<InvalidDataException>(() => store.ImportHermes(Source));
        command.CommandText = """
            CREATE TABLE messages(id INTEGER PRIMARY KEY, session_id TEXT, role TEXT, content TEXT);
            INSERT INTO messages VALUES(1, 'a', 'user', 'Hello');
            """;
        command.ExecuteNonQuery();
        var imported = Assert.Single(store.ImportHermes(Source));
        Assert.Equal("Hello", imported.Title);
        Assert.Equal("Hello", Assert.Single(store.ActiveMessages(imported.Id)).Content);
        Assert.Throws<InvalidDataException>(() => store.ImportHermes(Database));
    }

    private SqliteConnection OpenSource()
    {
        var connection = new SqliteConnection($"Data Source={Source};Pooling=False");
        connection.Open();
        return connection;
    }
}

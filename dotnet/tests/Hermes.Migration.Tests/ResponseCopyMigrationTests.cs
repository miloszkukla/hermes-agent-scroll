using Hermes.Storage;
using Microsoft.Data.Sqlite;

namespace Hermes.Migration.Tests;

public sealed class ResponseCopyMigrationTests
{
    [Fact]
    public void TypedBoundariesAreErrorResponsesOnlyAndKeepTheirExplicitOrdinalAcrossMigration()
    {
        var root = Directory.CreateTempSubdirectory("HermesCopyMigration-");
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(root.FullName, "source")).FullName;
            string target = Path.Combine(root.FullName, "native");
            string path = Path.Combine(source, "state.db");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var setup = db.CreateCommand();
                setup.CommandText = """
                    CREATE TABLE sessions(id TEXT PRIMARY KEY, title TEXT, started_at REAL);
                    CREATE TABLE messages(id INTEGER PRIMARY KEY, session_id TEXT, role TEXT, content TEXT,
                        display_kind TEXT, reasoning TEXT);
                    INSERT INTO sessions VALUES('p','Migrated',1700000000);
                    INSERT INTO messages VALUES
                        (1,'p','user','prompt','failed_turn',NULL),
                        (2,'p','assistant',$mixed,NULL,'hidden thoughts'),
                        (3,'p','tool','tool output','failed_turn',NULL),
                        (4,'p','assistant','Custom notice','failed_turn',NULL),
                        (5,'p','assistant','hidden row','hidden',NULL),
                        (6,'p','assistant',$hidden,NULL,NULL);
                    """;
                setup.Parameters.AddWithValue("$mixed", "\0json:" + """
                    [{"type":"thinking","text":"private reasoning"},{"type":"output_text","text":"answer"},
                     {"type":"tool_use","content":"private arguments"},{"text":"legacy"}]
                    """);
                setup.Parameters.AddWithValue("$hidden", "\0json:" + """
                    [{"type":"metadata","text":"private token"},{"type":"reasoning","text":"private chain"},
                     {"type":"image_url","image_url":"data:image/png;base64,Ynll"}]
                    """);
                setup.ExecuteNonQuery();
            }
            byte[] original = File.ReadAllBytes(path);
            var token = TestContext.Current.CancellationToken;
            var plan = HermesMigration.Preview(source, target, "bridge", cancellationToken: token);
            var profile = HermesMigration.Import(plan, token);
            using var store = new SessionStore(profile.SessionsPath, profile.Name);
            string id = Assert.Single(store.List()).Id;
            var rows = store.Messages(id);
            Assert.Equal(["user", "assistant", "tool", "assistant", "assistant"], rows.Select(x => x.Role));
            Assert.Equal([false, false, false, true, false], rows.Select(x => x.IsError));
            Assert.Empty(rows[4].Content);
            Assert.Equal(new CopyResponse(1, "answer\nlegacy"), store.ResponseForCopy(id));
            Assert.Equal(new CopyResponse(2, "Custom notice"), store.ResponseForCopy(id, 2));
            Assert.Throws<InvalidOperationException>(() => store.ResponseForCopy(id, 3));
            Assert.Throws<ArgumentOutOfRangeException>(() => store.ResponseForCopy(id, 4));
            using var imported = new SessionStore(":memory:");
            var copy = imported.ImportJson(store.ExportJson(id));
            Assert.Equal(new CopyResponse(1, "answer\nlegacy"), imported.ResponseForCopy(copy.Id));
            Assert.Equal(new CopyResponse(2, "Custom notice"), imported.ResponseForCopy(copy.Id, 2));
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { root.Delete(true); }
    }
}

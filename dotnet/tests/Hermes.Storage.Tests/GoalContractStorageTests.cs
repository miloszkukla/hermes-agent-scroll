using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class GoalContractStorageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesGoalContract-");
    private readonly SessionStore _store;
    private readonly string _id;
    private readonly GoalContract _contract = new("A readable report", "Compare the two summaries",
        "Preserve the examples", "Only the report", "Ask if the source is missing");
    private string Database => Path.Combine(_root.FullName, "conversations.db");

    public GoalContractStorageTests()
    {
        _store = new SessionStore(Database, "work");
        _id = _store.Create("New chat").Id;
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    private object? Sql(string query, string? value = null)
    {
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = query;
        if (value != null) command.Parameters.AddWithValue("$value", value);
        return command.ExecuteScalar();
    }

    private string Payload() => Assert.IsType<string>(Sql("SELECT criteria FROM session_goals"));

    [Fact]
    public void PlainArraysAreNotMigratedAndClearingTheLastFieldRestoresArrayCompatibility()
    {
        var original = _store.SetGoal(_id, "Review", 3, ["First", "Second"]);
        Assert.Equal("""["First","Second"]""", Payload());
        const string old = """ [ "First" , "Second" ] """;
        Sql("UPDATE session_goals SET criteria=$value", old);
        var unchanged = _store.GetGoal(_id)!;
        Assert.Null(unchanged.Contract);
        Assert.Equal(original.Criteria, unchanged.Criteria);
        Assert.Equal(old, Payload());

        var edited = _store.EditGoal(_id, original.Revision, original.Objective,
            contract: new(StopWhen: "Wait for input"), changeContract: true);
        Assert.Equal("""{"version":1,"criteria":["First","Second"],"contract":{"stop_when":"Wait for input"}}""", Payload());
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<string[]>(Payload()));
        using var second = new SessionStore(Database, "work");
        Assert.Equal(edited.Contract, second.GetGoal(_id)!.Contract);
        var removed = second.EditGoal(_id, edited.Revision, "Review", changeContract: true);
        Assert.Null(removed.Contract);
        Assert.Null(_store.GetGoal(_id)!.Contract);
        Assert.Equal("""["First","Second"]""", Payload());
    }

    [Fact]
    public void ImmutableContractAndChecklistSurviveUnrelatedEditsAndAreResetOnReplacement()
    {
        string[] input = ["First"];
        var saved = _store.SetGoal(_id, "Review", 4, input, contract: _contract);
        input[0] = "Changed";
        Assert.Equal("First", Assert.Single(saved.Criteria));
        var loaded = _store.GetGoal(_id)!;
        Assert.Equal(_contract, loaded.Contract);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)loaded.Criteria)[0] = "Changed");
        var edited = _store.EditGoal(_id, loaded.Revision, "New text", ["Second"], 5);
        Assert.Equal(_contract, edited.Contract);
        var changed = _store.EditGoal(_id, edited.Revision, "New text", contract: _contract with
        {
            Verification = "Review the new summary"
        }, changeContract: true);
        Assert.Equal(_contract with { Verification = "Review the new summary" }, _store.GetGoal(_id)!.Contract);
        var replaced = _store.SetGoal(_id, "Different task", 6, expectedRevision: changed.Revision);
        Assert.Null(replaced.Contract);
        Assert.Empty(replaced.Criteria);
        Assert.Equal("[]", Payload());
    }

    [Fact]
    public void WorstCaseEscapedUnicodeFitsTheBoundedEnvelope()
    {
        string field = new('界', 1000);
        string objective = new('界', 4000);
        var contract = new GoalContract(field, field, field);
        var saved = _store.SetGoal(_id, objective, 250, Enumerable.Repeat(field[..250], 16).ToArray(), contract: contract);
        Assert.InRange(Encoding.UTF8.GetByteCount(Payload()), 42_000, 49_152);
        var read = _store.GetGoal(_id)!;
        Assert.Equal(contract, read.Contract);
        Assert.Equal(saved.Criteria, read.Criteria);
        Assert.Equal(saved.Objective, read.Objective);
    }

    [Fact]
    public void InvalidInputCannotReplaceOrPartiallyEditValidState()
    {
        var saved = _store.SetGoal(_id, "Safe goal", 3, contract: _contract);
        var before = Payload();
        string full = new('a', 1000);
        GoalContract[] invalid = [new(), new(" "), new(null!), new("a\nb"), new("x\u200by"),
            new("<think>private</think>"), new(full + "b"), new(full, full, full, "d")];
        foreach (var contract in invalid)
        {
            Assert.ThrowsAny<ArgumentException>(() => _store.SetGoal(_id, "Bad", 1,
                expectedRevision: saved.Revision, contract: contract));
            Assert.ThrowsAny<ArgumentException>(() => _store.EditGoal(_id, saved.Revision, "Bad",
                contract: contract, changeContract: true));
        }
        Assert.ThrowsAny<ArgumentException>(() => _store.EditGoal(_id, saved.Revision, "\ud800"));
        Assert.ThrowsAny<ArgumentException>(() => _store.EditGoal(_id, saved.Revision, "Bad", ["\ud800"]));
        Assert.Equal(before, Payload());
        Assert.Equal(saved.Revision, _store.GetGoal(_id)!.Revision);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[42]")]
    [InlineData("""["before","  "]""")]
    [InlineData("""["\ud800"]""")]
    [InlineData("""["ignored\u0000suffix"]""")]
    [InlineData("""["extra "]""")]
    [InlineData("""{"criteria":[],"contract":{"outcome":"yes"}}""")]
    [InlineData("""{"version":2,"criteria":[],"contract":{"outcome":"yes"}}""")]
    [InlineData("""{"version":"1","criteria":[],"contract":{"outcome":"yes"}}""")]
    [InlineData("""{"version":1,"criteria":[],"contract":null}""")]
    [InlineData("""{"version":1,"criteria":[],"contract":{}}""")]
    [InlineData("""{"version":1,"criteria":[],"contract":{"outcome":null}}""")]
    [InlineData("""{"version":1,"criteria":[],"contract":{"outcome":"","verification":"test"}}""")]
    [InlineData("""{"version":1,"criteria":[],"contract":{"outcome":"yes","stopWhen":"bad"}}""")]
    [InlineData("""{"version":1,"criteria":[],"contract":{"outcome":"yes","outco\u006de":"no"}}""")]
    [InlineData("""{"version":1,"criteria":[],"contract":{"outcome":"a\nb"}}""")]
    [InlineData("""{"version":1,"criteria":[],"contract":{"outcome":"<think>private</think>"}}""")]
    [InlineData("""{"version":1,"criteria":[],"contract":{"outcome":"yes"},"extra":false}""")]
    [InlineData("""{"version":1,"criteria":[],"criteria":["other"],"contract":{"outcome":"yes"}}""")]
    [InlineData("""{"version":1,"criteria":{},"contract":{"outcome":"yes"}}""")]
    [InlineData("""{"version":1,"criteria":[null],"contract":{"outcome":"yes"}}""")]
    [InlineData("""{"version":1,"criteria":[],"contract":{"outcome":42}}""")]
    [InlineData("""{"version":1,"criteria":[],"contract":{"unknown":"private-fixture"}}""")]
    [InlineData("""[] {}""")]
    public void MalformedStoredStateCannotBeReadRunClearedOrReplaced(string malformed)
    {
        var saved = _store.SetGoal(_id, "Safe goal", 3, contract: _contract);
        var review = _store.ReviewModel(_id);
        Sql("UPDATE session_goals SET criteria=$value", malformed);
        var error = Assert.Throws<InvalidDataException>(() => _store.GetGoal(_id));
        Assert.DoesNotContain("private-fixture", error.ToString());
        Assert.Null(error.InnerException);
        Assert.Throws<InvalidDataException>(() => _store.BeginGoalRun(_id, saved.Revision));
        Assert.Throws<InvalidDataException>(() => _store.ClearGoal(_id, saved.Revision));
        Assert.Throws<InvalidDataException>(() => _store.SetGoal(_id, "Bad", 1, expectedRevision: saved.Revision));
        Assert.Throws<InvalidDataException>(() => _store.PublishGoalContract(review.Boundary, review.Revision,
            saved.Revision, "Bad", [], 1, _contract, true, TestContext.Current.CancellationToken));
        Assert.Equal(malformed, Payload());
    }

    [Theory]
    [InlineData("objective=printf('%*s',12001,'x')")]
    [InlineData("criteria='[]'||printf('%*s',49151,' ')")]
    [InlineData("criteria='[\"'||printf('%*s',4001,'x')||'\"]'")]
    [InlineData("criteria=CAST(X'5B22FF225D' AS TEXT)")]
    [InlineData("objective=CAST(X'41FF42' AS TEXT)")]
    [InlineData("objective='hidden'||char(0)||'suffix'")]
    [InlineData("reason=printf('%*s',12001,'x')")]
    [InlineData("verdict='not-a-verdict'")]
    [InlineData("wait_seconds=10")]
    [InlineData("status=2")]
    [InlineData("status=1,run_id='invalid'")]
    [InlineData("status=1,run_id=printf('%*s',33000,'x')")]
    [InlineData("updated=-1")]
    public void UntrustedStoredColumnsNeverTruncateIntoAnAcceptedGoal(string update)
    {
        _store.SetGoal(_id, "Review", 2);
        Sql("UPDATE session_goals SET " + update);
        Assert.Throws<InvalidDataException>(() => _store.GetGoal(_id));
    }
}

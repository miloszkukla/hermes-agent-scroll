using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    private static readonly UTF8Encoding GoalUtf8 = new(false, true);

    private static string EncodeGoalCriteria(SessionGoal goal)
    {
        _ = GoalUtf8.GetByteCount(goal.Objective);
        if (goal.Reason != null) _ = GoalUtf8.GetByteCount(goal.Reason);
        if (goal.Contract is not { } contract)
            return JsonSerializer.Serialize(goal.Criteria);

        contract.Validate();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        Add("outcome", contract.Outcome);
        Add("verification", contract.Verification);
        Add("constraints", contract.Constraints);
        Add("boundaries", contract.Boundaries);
        Add("stop_when", contract.StopWhen);
        return JsonSerializer.Serialize(new { version = 1, criteria = goal.Criteria, contract = fields });

        void Add(string name, string value)
        {
            if (value.Length != 0) fields.Add(name, value);
        }
    }

    private static InvalidDataException InvalidGoalData() =>
        new("The saved goal has invalid data. Check this profile before changing or running the goal.");

    private static (IReadOnlyList<string> Criteria, GoalContract? Contract) DecodeGoalCriteria(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
        {
            MaxDepth = 3,
            AllowDuplicateProperties = false
        });
        var root = document.RootElement;
        var list = root;
        GoalContract? contract = null;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.EnumerateObject().Count() != 3 ||
                !root.TryGetProperty("version", out var version) || version.GetInt32() != 1 ||
                !root.TryGetProperty("criteria", out list) ||
                !root.TryGetProperty("contract", out var fields) || fields.ValueKind != JsonValueKind.Object)
                throw InvalidGoalData();

            contract = new GoalContract();
            foreach (var field in fields.EnumerateObject())
            {
                if (field.Value.GetString() is not { Length: > 0 } value) throw InvalidGoalData();
                contract = field.Name switch
                {
                    "outcome" => contract with { Outcome = value },
                    "verification" => contract with { Verification = value },
                    "constraints" => contract with { Constraints = value },
                    "boundaries" => contract with { Boundaries = value },
                    "stop_when" => contract with { StopWhen = value },
                    _ => throw InvalidGoalData()
                };
            }
            contract.Validate();
        }

        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 16)
            throw InvalidGoalData();
        var raw = list.EnumerateArray().Select(item => item.GetString() ?? throw InvalidGoalData()).ToArray();
        var criteria = GoalCriteria(raw);
        if (!criteria.SequenceEqual(raw, StringComparer.Ordinal)) throw InvalidGoalData();
        return (criteria, contract);
    }

    // The SQL projection returns an empty blob for oversized text before any managed
    // allocation. Decode strictly so malformed UTF-8 cannot turn into a different goal.
    private static GoalEntry DecodeGoal(SqliteDataReader row, string id)
    {
        try
        {
            var (criteria, contract) = DecodeGoalCriteria(row.GetFieldValue<byte[]>(1));
            var status = (GoalStatus)Number(2);
            var turns = Number(3);
            var budget = GoalBudget(Number(4));
            var total = row.GetInt64(5);
            var revision = row.GetInt64(6);
            long? answer = row.IsDBNull(7) ? null : row.GetInt64(7);
            string? verdict = Optional(8);
            int? wait = row.IsDBNull(10) ? null : Number(10);
            string? run = Optional(13), step = Optional(14);
            var boundary = row.GetInt64(15);
            if (!Enum.IsDefined(status) || turns < 0 || turns > budget || total < turns || revision <= 0 ||
                answer is <= 0 || boundary < 0 ||
                verdict is not (null or "done" or "continue" or "blocked" or "needs_user" or "needs_external" or "wait" or "error") ||
                (status == GoalStatus.Done) != (verdict == "done") ||
                (verdict == "wait" ? wait is not (>= 1 and <= 1800) : wait != null) ||
                (status == GoalStatus.Running) != (run != null) || step != null && run == null ||
                run != null && !Guid.TryParseExact(run, "N", out _) ||
                step != null && !Guid.TryParseExact(step, "N", out _))
                throw InvalidGoalData();

            var goal = new SessionGoal(id, Required(0), criteria, status, turns, budget, total, revision, answer,
                verdict, Optional(9), wait, Utc(row.GetInt64(11)), Utc(row.GetInt64(12))) { Contract = contract };
            return new(goal, run, step, boundary);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or
            InvalidCastException or FormatException or OverflowException)
        {
            throw InvalidGoalData();
        }

        int Number(int index) => checked((int)row.GetInt64(index));
        string? Optional(int index) => row.IsDBNull(index) ? null : Required(index);
        string Required(int index)
        {
            var text = GoalUtf8.GetString(row.GetFieldValue<byte[]>(index));
            return text == AutomationText(text) ? text : throw InvalidGoalData();
        }
    }
}

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    private static readonly JsonSerializerOptions ExportOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static decimal Epoch(DateTimeOffset value) =>
        (value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / (decimal)TimeSpan.TicksPerSecond;

    /// <summary>A full session snapshot in the Hermes sessions export shape. May include private data.</summary>
    public string ExportJson(string id) => Read(tx =>
    {
        var session = Require(tx, id);
        var interrupted = Interruptions(tx, id);
        return JsonSerializer.Serialize(new
        {
            id,
            source = "desktop",
            title = session.Title,
            model = session.Model,
            cwd = session.Workspace,
            parent_session_id = session.ParentId,
            started_at = Epoch(session.CreatedAt),
            last_activity_at = Epoch(session.UpdatedAt),
            pinned = session.Pinned,
            archived = session.Archived,
            input_tokens = session.InputTokens,
            output_tokens = session.OutputTokens,
            _hermes_dotnet_usage = ExportUsage(tx, id),
            message_count = session.MessageCount,
            messages = Rows(tx, id).Select(row => WireMessage(row, interrupted))
        }, ExportOptions);
    });

    private static IReadOnlyList<object>? ExportUsage(SqliteTransaction tx, string id)
    {
        var tiers = ExportTiers(tx, id);
        using var select = Command(tx, """
            SELECT day, model, input_tokens, output_tokens, cached_tokens, u.requests, c.requests
            FROM usage_by_day u LEFT JOIN usage_codex_unknown c USING(session_id,day,model)
            WHERE session_id=$id ORDER BY day, model
            """, ("id", id));
        using var row = select.ExecuteReader();
        var days = new List<object>();
        while (row.Read())
            days.Add(new
            {
                day = DateOnly.FromDayNumber(row.GetInt32(0)),
                model = row.GetString(1),
                input_tokens = row.GetInt64(2),
                output_tokens = row.GetInt64(3),
                cached_tokens = row.GetInt64(4),
                requests = row.GetInt64(5),
                codex_unknown_requests = row.IsDBNull(6) ? null : (long?)row.GetInt64(6),
                service_tiers = tiers.GetValueOrDefault((row.GetInt32(0), row.GetString(1)))
            });
        return days.Count == 0 ? null : days;
    }

    private static object WireMessage(StoredMessage row, Dictionary<long, bool> interrupted)
    {
        var message = row.Message;
        return new
        {
            role = message.Role,
            content = message.Content,
            timestamp = Epoch(message.Timestamp!.Value),
            tool_calls = message.ToolCalls?.Select(call => new
            {
                id = call.Id,
                type = "function",
                function = new { name = call.Name, arguments = call.Arguments }
            }),
            tool_call_id = message.ToolCallId,
            tool_name = message.ToolName,
            is_error = message.IsError,
            attachments = message.Attachments?.Select(file => new
            {
                name = file.Name,
                media_type = file.MediaType,
                data_base64 = file.DataBase64
            }),
            reasoning = message.Reasoning,
            active = row.Active,
            compacted = !row.Active,
            _hermes_dotnet_interruption = row.Visible && interrupted.TryGetValue(message.Sequence, out var first)
                ? first ? "start" : "continued" : null,
            display_kind = row.Visible ? null : "hidden",
            _compressed_summary = !row.Visible && row.SummaryFor != 0
        };
    }

    /// <summary>Readable transcript without system instructions, private reasoning or attachment bytes.</summary>
    public string ExportMarkdown(string id) => Read(tx =>
    {
        var session = Require(tx, id);
        var text = new StringBuilder();
        text.AppendLine($"# Session: {session.Title}").AppendLine();
        text.AppendLine($"- Session ID: `{session.Id}`");
        if (session.Model is { Length: > 0 } model)
            text.AppendLine($"- Model: `{Whitespace().Replace(model, " ")}`");
        text.AppendLine($"- Started: {TimeLabel(session.CreatedAt)}").AppendLine();
        foreach (var row in Rows(tx, id, "m.visible=1 AND m.role NOT IN ('system','developer')"))
        {
            var message = row.Message;
            string label = message.Role switch
            {
                "user" => "User",
                "assistant" => "Assistant",
                "tool" => "Tool: " + Whitespace().Replace(message.ToolName ?? "tool", " "),
                _ => Whitespace().Replace(message.Role, " ")
            };
            text.AppendLine($"## {label} - {TimeLabel(message.Timestamp!.Value)}").AppendLine();
            if (message.Role == "tool")
            {
                text.AppendLine($"<details><summary>{WebUtility.HtmlEncode(message.ToolName ?? "tool")}</summary>").AppendLine();
                Fence(text, message.Content);
                text.AppendLine("</details>").AppendLine();
            }
            else if (message.Content.Length != 0)
                text.AppendLine(message.Content).AppendLine();
            foreach (var call in message.ToolCalls ?? [])
            {
                text.AppendLine($"**{WebUtility.HtmlEncode(call.Name)}**").AppendLine();
                Fence(text, call.Arguments);
            }
            foreach (var attachment in message.Attachments ?? [])
                text.AppendLine($"_Attachment: {WebUtility.HtmlEncode(attachment.Name)}_").AppendLine();
        }
        return text.ToString();
    });

    private static string TimeLabel(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static void Fence(StringBuilder text, string value)
    {
        int longest = 2, run = 0;
        foreach (char ch in value)
        {
            run = ch == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        string fence = new('`', longest + 1);
        text.Append(fence).AppendLine("text").AppendLine(value).AppendLine(fence).AppendLine();
    }
}

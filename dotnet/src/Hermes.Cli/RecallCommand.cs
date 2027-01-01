using System.Globalization;
using System.Text;
using System.Text.Json;
using Hermes.History;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private int Recall(string request, CancellationToken token, Conversation? active = null)
    {
        bool interactive = active != null;
        if (!interactive && (_args.Has("archived") || _args.Has("continue")))
            throw new ArgumentException("Recall uses active sessions. Select one with --session-id or browse with no query.");
        string? Option(string name) => interactive ? null : _args.Get(name);
        string? session = Option("session-id") ?? Option("resume");
        string? anchor = Option("around-message-id");
        if (Option("query") is { } query)
        {
            if (request.Length != 0)
                throw new ArgumentException("Supply only one recall query.");
            request = query;
        }
        if (request.StartsWith("@session:", StringComparison.Ordinal))
        {
            if (session != null)
                throw new ArgumentException("Supply only one session link or ID.");
            var parts = request.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            session = parts[0];
            request = parts.ElementAtOrDefault(1) ?? "";
        }
        if (session != null && request.StartsWith('#') && request.Length > 1 && request.Skip(1).All(char.IsAsciiDigit))
        {
            if (anchor != null)
                throw new ArgumentException("Supply only one message anchor.");
            anchor = request[1..];
            request = "";
        }
        long? messageId = null;
        if (anchor != null)
        {
            if (!long.TryParse(anchor, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id < 1)
                throw new ArgumentException("Supply a positive message ID.");
            if (!string.IsNullOrWhiteSpace(request))
                throw new ArgumentException("Use a message anchor or a query for this session.");
            messageId = id;
        }
        int? limit = interactive ? null : _args.Number("limit");
        int window = interactive ? 5 : _args.Number("window") ?? 5;
        if (limit is < 1 or > 10 || window is < 1 or > 20)
            throw new ArgumentException("Use --limit 1–10 and --window 1–20.");
        var payload = JsonSerializer.SerializeToElement(new
        {
            query = string.IsNullOrWhiteSpace(request) ? null : request,
            session_id = session,
            around_message_id = messageId,
            window,
            limit,
            role_filter = Option("role-filter"),
            sort = Option("sort"),
            detail = Option("detail"),
            after = Option("after"),
            before = Option("before"),
            exclude_session_ids = interactive ? null : _args.All("exclude-session-id"),
            include_lineage = !interactive && _args.Has("include-lineage")
        }, Json);
        var result = SessionSearch.Execute(_host.Store, active?.Session?.Id ?? "", payload, ResearchSecrets(), token);
        var response = JsonSerializer.Deserialize<JsonElement>(result.Content);
        if (!result.IsError)
            return Print(response, _args.Json ? "" : FormatRecall(response));
        if (_args.Json)
            Emit(response);
        else
            diagnostics.WriteLine(Clean(response.GetProperty("error").GetString() ?? "History search failed."));
        return 2;
    }

    private static string FormatRecall(JsonElement response)
    {
        var lines = new StringBuilder();
        static string Read(JsonElement record, string name) =>
            record.TryGetProperty(name, out var value) ? value.ToString() : "";

        void Messages(JsonElement record)
        {
            if (!record.TryGetProperty("messages", out var messages))
                return;
            foreach (var row in messages.EnumerateArray())
            {
                lines.Append(row.TryGetProperty("anchor", out _) ? "› " : "  ")
                    .Append('#').Append(Read(row, "id")).Append(' ').Append(Read(row, "role"));
                if (row.TryGetProperty("compacted", out _))
                    lines.Append(" (compacted)");
                lines.Append("  ").AppendLine(Read(row, "content"));
            }
        }

        if (response.TryGetProperty("results", out var results))
        {
            foreach (var item in results.EnumerateArray())
            {
                lines.Append(Read(item, "link"));
                if (item.TryGetProperty("match_message_id", out var anchor))
                    lines.Append(" #").Append(anchor.GetInt64());
                lines.Append("  ").AppendLine(Read(item, "title"));
                if (item.TryGetProperty("preview", out var preview))
                    lines.Append("  ").AppendLine(preview.GetString());
                else
                    Messages(item);
            }
            if (results.GetArrayLength() == 0 && !response.TryGetProperty("message", out _))
                lines.AppendLine("No earlier conversations in this selection.");
        }
        else
        {
            lines.Append(Read(response, "link")).Append("  ")
                .AppendLine(Read(response.GetProperty("session_meta"), "title"));
            Messages(response);
        }
        if (response.TryGetProperty("message", out var message))
            lines.AppendLine(message.GetString());
        if (response.TryGetProperty("hint", out var hint))
            lines.AppendLine(hint.GetString());
        return lines.ToString().TrimEnd();
    }
}

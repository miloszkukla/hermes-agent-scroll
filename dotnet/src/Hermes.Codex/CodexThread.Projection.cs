using System.Text.Json;
using Hermes.Core;

namespace Hermes.Codex;

internal sealed partial class CodexThread
{
    // Do not retain deltas, analysis, usage totals, raw notifications or server diagnostics.
    private sealed class Projection(string threadId, string turnId, string input)
    {
        private sealed class Item(string type)
        {
            internal string Type { get; } = type;
            internal bool Started { get; set; }
            internal bool Complete { get; set; }
            internal string? Phase { get; set; }
            internal bool Summarized { get; set; }
        }

        private readonly Dictionary<string, Item> _items = new(StringComparer.Ordinal);
        private bool _started;
        private string? _user;
        private string? _answerId;
        private string? _answer;
        private TokenUsage? _usage;
        private int _deltaBytes;

        internal string Id => turnId;
        internal bool Completed { get; private set; }

        internal void Begin(JsonElement turn)
        {
            ValidateTurn(turn, "inProgress");
            Require(Empty(turn, "items"));
        }

        private void ValidateTurn(JsonElement turn, string status)
        {
            Require(Is(turn, "id", turnId) && Is(turn, "status", status) && Missing(turn, "error") &&
                (Missing(turn, "rootTurnId") || Is(turn, "rootTurnId", turnId)) &&
                (Missing(turn, "threadId") || Is(turn, "threadId", threadId)));
            foreach (var field in turn.EnumerateObject())
                Require(field.Name is "clientTurnId" or "completedAt" or "durationMs" or "error" or "id" or "items" or
                    "itemsView" or "rootTurnId" or "startedAt" or "status" or "threadId");
            if (turn.TryGetProperty("itemsView", out var view))
            {
                Require(view.GetString() is "notLoaded" or "summary" or "full");
                if (view.ValueEquals("notLoaded")) Require(Empty(turn, "items"));
            }
        }

        internal void Observe(CodexNotice notice)
        {
            var p = notice.Params;
            Require(!Completed && Is(p, "threadId", threadId));
            if (notice.Method is "turn/started" or "turn/completed")
            {
                Require(!p.TryGetProperty("turnId", out _) || Is(p, "turnId", turnId));
                var turn = Object(p, "turn");
                if (notice.Method == "turn/started")
                {
                    Require(!_started && _items.Count == 0);
                    Begin(turn);
                    _started = true;
                }
                else
                {
                    ValidateTurn(turn, "completed");
                    foreach (var item in turn.GetProperty("items").EnumerateArray())
                        ObserveItem(item, started: false, echo: true);
                    if (Is(turn, "itemsView", "full")) Require(_items.Values.All(entry => entry.Summarized));
                    Completed = true;
                }
                return;
            }

            Require(Is(p, "turnId", turnId));
            switch (notice.Method)
            {
                case "item/started":
                case "item/completed":
                    var item = Object(p, "item");
                    Require(Missing(p, "itemId") || Is(p, "itemId", CodexThread.Id(item, "id")));
                    ObserveItem(item, notice.Method == "item/started", echo: false);
                    break;
                case "item/agentMessage/delta":
                    Track(CodexThread.Id(p, "itemId"), "agentMessage", echo: false);
                    _deltaBytes = checked(_deltaBytes + Utf8.GetByteCount(p.GetProperty("delta").GetString()!));
                    Require(_deltaBytes <= 2 * MaxOutput);
                    break;
                case "item/reasoning/textDelta":
                case "item/reasoning/summaryTextDelta":
                case "item/reasoning/summaryPartAdded":
                    Track(CodexThread.Id(p, "itemId"), "reasoning", echo: false);
                    Require(notice.Method == "item/reasoning/summaryPartAdded" || Has(p, "delta", JsonValueKind.String));
                    Count(p, notice.Method == "item/reasoning/textDelta" ? "contentIndex" : "summaryIndex");
                    break;
                case "thread/tokenUsage/updated":
                    _usage = ReadUsage(Object(Object(p, "tokenUsage"), "last"));
                    break;
                default:
                    // Includes tool activity, plans, sub-agents, context changes, reroutes and all errors.
                    throw new InvalidDataException();
            }
        }

        private Item Track(string id, string type, bool echo)
        {
            Require(echo || _answerId == null);
            if (!_items.TryGetValue(id, out var item))
            {
                Require(!echo && _items.Count < 512);
                _items.Add(id, item = new(type));
            }
            Require(item.Type == type && item.Complete == echo && !item.Summarized);
            return item;
        }

        private void ObserveItem(JsonElement value, bool started, bool echo)
        {
            string id = CodexThread.Id(value, "id");
            string type = CodexThread.Id(value, "type");
            Require((Missing(value, "threadId") || Is(value, "threadId", threadId)) &&
                (Missing(value, "turnId") || Is(value, "turnId", turnId)));
            foreach (var field in value.EnumerateObject())
            {
                if (field.Name is "id" or "type" or "threadId" or "turnId" or "startedAtMs" or "completedAtMs") continue;
                Require(type switch
                {
                    "userMessage" => field.Name is "clientId" or "content",
                    "agentMessage" => field.Name is "delivery" or "fileEnvironment" or "memoryCitation" or "moderation" or
                        "phase" or "questions" or "text",
                    "reasoning" => field.Name is "content" or "summary" &&
                        field.Value.EnumerateArray().All(part => part.ValueKind == JsonValueKind.String),
                    _ => false
                });
            }
            var item = Track(id, type, echo);
            Require(!started || !item.Started);
            if (started) item.Started = true;
            if (echo) item.Summarized = true;
            if (!started) item.Complete = true;
            switch (type)
            {
                case "userMessage":
                    var content = value.GetProperty("content");
                    Require((_user == null || _user == id) && content.GetArrayLength() == 1 &&
                        Is(content[0], "type", "text") && Is(content[0], "text", input) &&
                        (!content[0].TryGetProperty("text_elements", out _) || Empty(content[0], "text_elements")));
                    foreach (var field in content[0].EnumerateObject()) Require(field.Name is "type" or "text" or "text_elements");
                    _user = id;
                    break;
                case "agentMessage":
                    ObserveAssistant(value, item, id, started, echo);
                    break;
                case "reasoning":
                    break;
                default:
                    throw new InvalidDataException();
            }
        }

        private void ObserveAssistant(JsonElement value, Item item, string id, bool started, bool echo)
        {
            Require(Missing(value, "memoryCitation") && Missing(value, "fileEnvironment") && Missing(value, "delivery") &&
                (Missing(value, "questions") || Empty(value, "questions")));
            if (!Missing(value, "moderation"))
            {
                var moderation = Object(value, "moderation");
                Require(Has(moderation, "moderated", JsonValueKind.False) && Missing(moderation, "display"));
            }
            string? phase = Missing(value, "phase") ? null : value.GetProperty("phase").GetString();
            Require(phase is null or "commentary" or "partial_answer" or "final_answer");
            Require((item.Phase == null && !echo || item.Phase == phase) && Has(value, "text", JsonValueKind.String));
            item.Phase = phase;
            if (started || phase is "commentary" or "partial_answer") return;

            var text = value.GetProperty("text").GetString()!;
            if (echo)
            {
                Require(id == _answerId && text == _answer);
                return;
            }
            Require(_answerId == null && ValidText(text, MaxOutput) &&
                !text.Contains("<turn_aborted>", StringComparison.Ordinal) &&
                !text.Contains("<turn_aborted/>", StringComparison.Ordinal));
            _answerId = id;
            _answer = text;
        }

        private static long Count(JsonElement value, string name)
        {
            long count = value.GetProperty(name).GetInt64();
            Require(count >= 0);
            return count;
        }

        private static TokenUsage ReadUsage(JsonElement last)
        {
            long input = Count(last, "inputTokens"), output = Count(last, "outputTokens");
            long cached = Count(last, "cachedInputTokens");
            long total = checked(input + output);
            Require(cached <= input);
            if (last.TryGetProperty("totalTokens", out _)) Require(Count(last, "totalTokens") == total);
            if (last.TryGetProperty("reasoningOutputTokens", out _)) Require(Count(last, "reasoningOutputTokens") <= output);
            if (last.TryGetProperty("cacheWriteInputTokens", out _)) Count(last, "cacheWriteInputTokens");
            return new(input, output, cached);
        }

        internal CodexReply Finish()
        {
            Require(Completed && _answer != null && _items.Values.All(item => item.Complete));
            return new(_answer!, _usage);
        }
    }
}

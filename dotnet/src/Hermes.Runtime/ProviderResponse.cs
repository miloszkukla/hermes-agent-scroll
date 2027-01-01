using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Runtime;

/// <summary>One response accumulator per physical request. Never dispatch tools from deltas.</summary>
internal sealed class ProviderResponse(ProviderKind kind, Action<string> onText)
{
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _reasoning = new();
    private readonly SortedDictionary<int, Call> _calls = [];
    private readonly Dictionary<string, int> _itemIndexes = [];
    private readonly Dictionary<(int Output, int Part), int> _responseLengths = [];
    private string? _stop;
    private long _input, _output, _cached, _created;
    private bool _hasUsage;

    public bool IsComplete { get; private set; }

    internal void Read(JsonElement frame, bool streaming, string? eventName = null)
    {
        if (frame.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected a JSON object in the provider response.");
        string? type = frame.Text("type") ?? eventName;
        if (frame.Field("error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            type is "error" or "response.failed")
            throw new InvalidDataException("The provider reported an error while generating a reply.");
        switch (kind)
        {
            case ProviderKind.ChatCompletions:
                Chat(frame);
                break;
            case ProviderKind.Responses:
                Responses(frame, type, streaming);
                break;
            case ProviderKind.Anthropic:
                Anthropic(frame, type, streaming);
                break;
        }
        if (!streaming)
            IsComplete = true;
    }

    internal void EndOfStream()
    {
        if (kind == ProviderKind.ChatCompletions)
            IsComplete = true;
    }

    internal ChatMessage Finish(Action<TokenUsage>? onUsage)
    {
        if (_hasUsage)
        {
            long input = kind == ProviderKind.Anthropic ? checked(_input + _cached + _created) : _input;
            onUsage?.Invoke(new(input, _output, _cached));
        }
        if (!IsComplete && !(kind == ProviderKind.ChatCompletions && _stop != null))
            throw new InvalidDataException("The provider stream ended before the reply was complete.");
        var stop = _stop?.Trim().ToLowerInvariant().Replace('-', '_');
        if (stop is "length" or "max_tokens" or "max_output_tokens" or "model_context_window_exceeded")
            throw new InvalidDataException("The model reached its output limit. Reduce the request or increase the output budget.");
        if (stop is "content_filter" or "error" or "incomplete" or "failed" or "cancelled" or "canceled" or "in_progress"
            or "aborted" or "insufficient_system_resource" or "network_error")
            throw new InvalidDataException("The provider stopped before completing the response.");
        if (_calls.Count != 0 && stop is not (null or "tool_calls" or "tool_use" or "stop" or "end_turn"))
            throw new InvalidDataException("The provider did not finish the tool request.");
        if (_calls.Count == 0 && string.IsNullOrWhiteSpace(_text.ToString()))
            throw new InvalidDataException("The model returned no visible response.");
        return new("assistant", _text.ToString(),
            ToolCalls: _calls.Count == 0 ? null : _calls.Values.Select(call => call.ToToolCall()).ToArray(),
            Reasoning: _reasoning.Length > 0 ? _reasoning.ToString() : null);
    }

    private void Chat(JsonElement root)
    {
        ReadUsage(root.Field("usage"));
        foreach (var choice in root.Items("choices"))
        {
            if (choice.Number("index") is > 0)
                continue;
            _stop = choice.Text("finish_reason") ?? _stop;
            var delta = choice.Field("delta");
            if (delta.ValueKind != JsonValueKind.Object)
                delta = choice.Field("message");
            Append(delta.Text("content") ?? delta.Text("refusal"));
            foreach (var block in delta.Items("content"))
                if (block.Text("type") is "text" or "output_text")
                    Append(block.Text("text"));
            _reasoning.Append(delta.Text("reasoning_content") ?? delta.Text("reasoning"));

            int position = 0;
            foreach (var entry in delta.Items("tool_calls"))
            {
                var function = entry.Field("function");
                var call = GetCall(entry.Index("index", position++));
                call.Id = entry.Text("id") ?? call.Id;
                if (function.Text("name") is { } name && name != call.Name)
                    call.Name += name;
                call.Arguments.Append(function.RawValue("arguments"));
            }
            break;
        }
    }

    private void Responses(JsonElement frame, string? type, bool streaming)
    {
        if (!streaming)
        {
            ReadResponse(frame);
            return;
        }
        int index = frame.Index("output_index", -1);
        if (index < 0 && frame.Text("item_id") is { } id && _itemIndexes.TryGetValue(id, out int mapped))
            index = mapped;
        if (index < 0)
            index = 0;
        int part = frame.Index("content_index", 0);
        switch (type)
        {
            case "response.output_text.delta":
            case "response.refusal.delta":
                ResponseText(index, part, frame.Text("delta"), snapshot: false);
                break;
            case "response.output_text.done":
            case "response.refusal.done":
                ResponseText(index, part, frame.Text("text") ?? frame.Text("refusal"), snapshot: true);
                break;
            case "response.reasoning_summary_text.delta":
                _reasoning.Append(frame.Text("delta"));
                break;
            case "response.output_item.added":
            case "response.output_item.done":
                ResponseItem(index, frame.Field("item"));
                break;
            case "response.function_call_arguments.delta":
                GetCall(index).Arguments.Append(frame.Text("delta"));
                break;
            case "response.function_call_arguments.done":
                var call = GetCall(index);
                call.Name = frame.Text("name") ?? call.Name;
                call.SetArguments(frame.RawValue("arguments"));
                break;
            case "response.completed":
            case "response.incomplete":
                ReadResponse(frame.Field("response"));
                if (type == "response.incomplete" && _stop != "max_output_tokens")
                    _stop = "incomplete";
                IsComplete = true;
                break;
        }
    }

    private void ReadResponse(JsonElement response)
    {
        ReadUsage(response.Field("usage"));
        string? status = response.Text("status");
        if (status is not (null or "completed"))
            _stop = response.Field("incomplete_details").Text("reason") == "max_output_tokens" ? "max_output_tokens" : "incomplete";
        int index = 0;
        foreach (var item in response.Items("output"))
            ResponseItem(index++, item);
        if (_text.Length == 0)
            Append(response.Text("output_text"));
    }

    private void ResponseItem(int index, JsonElement item)
    {
        if (item.Text("id") is { } id)
        {
            if (_itemIndexes.TryGetValue(id, out int known))
                index = known;
            else
                _itemIndexes.Add(id, index);
        }
        if (item.Text("type") == "function_call")
        {
            var call = GetCall(index);
            call.Id = item.Text("call_id") ?? call.Id;
            call.Name = item.Text("name") ?? call.Name;
            call.SetArguments(item.RawValue("arguments"));
        }
        else if (item.Text("type") == "message")
        {
            int part = 0;
            foreach (var block in item.Items("content"))
                ResponseText(index, part++, block.Text("text") ?? block.Text("refusal"), snapshot: true);
        }
    }

    private void ResponseText(int output, int part, string? text, bool snapshot)
    {
        if (string.IsNullOrEmpty(text))
            return;
        int emitted = _responseLengths.GetValueOrDefault((output, part));
        if (snapshot && text.Length <= emitted)
            return;
        string delta = snapshot ? text[emitted..] : text;
        _responseLengths[(output, part)] = emitted + delta.Length;
        Append(delta);
    }

    private void Anthropic(JsonElement frame, string? type, bool streaming)
    {
        if (!streaming)
        {
            ReadUsage(frame.Field("usage"));
            _stop = frame.Text("stop_reason");
            int position = 0;
            foreach (var block in frame.Items("content"))
                AnthropicBlock(position++, block);
            return;
        }
        int index = frame.Index("index", 0);
        var delta = frame.Field("delta");
        switch (type)
        {
            case "message_start":
                ReadUsage(frame.Field("message").Field("usage"));
                break;
            case "content_block_start":
                AnthropicBlock(index, frame.Field("content_block"));
                break;
            case "content_block_delta":
                switch (delta.Text("type"))
                {
                    case "text_delta":
                        Append(delta.Text("text"));
                        break;
                    case "input_json_delta":
                        GetCall(index).Arguments.Append(delta.Text("partial_json"));
                        break;
                    case "thinking_delta":
                        _reasoning.Append(delta.Text("thinking"));
                        break;
                }
                break;
            case "message_delta":
                ReadUsage(frame.Field("usage"));
                _stop = delta.Text("stop_reason") ?? _stop;
                break;
            case "message_stop":
                IsComplete = true;
                break;
        }
    }

    private void AnthropicBlock(int index, JsonElement block)
    {
        switch (block.Text("type"))
        {
            case "tool_use":
                var call = GetCall(index);
                call.Id = block.Text("id") ?? "";
                call.Name = block.Text("name") ?? "";
                call.InitialInput = block.RawValue("input");
                break;
            case "text":
                Append(block.Text("text"));
                break;
            case "thinking":
                _reasoning.Append(block.Text("thinking"));
                break;
        }
    }

    private void Append(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        _text.Append(text);
        onText(text);
    }

    private void ReadUsage(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object)
            return;
        _hasUsage = true;
        _input = usage.Number("input_tokens") ?? usage.Number("prompt_tokens") ?? _input;
        _output = usage.Number("output_tokens") ?? usage.Number("completion_tokens") ?? _output;
        _cached = usage.Field("input_tokens_details").Number("cached_tokens")
            ?? usage.Field("prompt_tokens_details").Number("cached_tokens")
            ?? usage.Number("cache_read_input_tokens") ?? _cached;
        _created = usage.Number("cache_creation_input_tokens") ?? _created;
    }

    private Call GetCall(int index)
    {
        if (_calls.TryGetValue(index, out var existing))
            return existing;
        if (_calls.Count >= 128)
            throw new InvalidDataException("The provider requested too many tools in one reply.");
        return _calls[index] = new();
    }

    private sealed class Call
    {
        public string Id = "";
        public string Name = "";
        public string? InitialInput;
        public readonly StringBuilder Arguments = new();

        public void SetArguments(string? complete)
        {
            if (!string.IsNullOrEmpty(complete))
                Arguments.Clear().Append(complete);
        }

        public ToolCall ToToolCall() =>
            new(Id, Name, Arguments.Length == 0 ? InitialInput ?? "{}" : Arguments.ToString());
    }
}

internal static class JsonFields
{
    internal static JsonElement Field(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) ? item : default;

    internal static IEnumerable<JsonElement> Items(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    internal static string? Text(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    internal static string? RawValue(this JsonElement value, string name) => value.Field(name) switch
    {
        { ValueKind: JsonValueKind.String } text => text.GetString(),
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
        var item => item.GetRawText()
    };

    internal static long? Number(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out long n) && n >= 0 ? n : null;

    internal static int Index(this JsonElement value, string name, int fallback) =>
        value.Number(name) is { } number && number <= int.MaxValue ? (int)number : fallback;
}

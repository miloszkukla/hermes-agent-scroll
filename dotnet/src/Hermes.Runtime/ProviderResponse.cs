using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Runtime;

/// <summary>One response accumulator per physical request. Never dispatch tools from deltas.</summary>
internal sealed class ProviderResponse(ProviderKind kind, Action<string> onText, ReasoningCapture? capture = null)
{
    private readonly StringBuilder _text = new();
    private readonly Context.InlineReasoning? _inline = kind == ProviderKind.ChatCompletions ? new() : null;
    private readonly StringBuilder _reasoning = new();
    private readonly SortedDictionary<int, Call> _calls = [];
    private readonly ResponseSequence _outputItems = new();
    private readonly ChatCallSequence? _chatCalls = kind == ProviderKind.ChatCompletions ? new() : null;
    private readonly Dictionary<int, string> _privatePhases = [];
    internal IEnumerable<int> OutputOrder => _outputItems.Order();
    private readonly Dictionary<(int Output, int Part), int> _responseLengths = [];
    private string? _stop;
    private readonly ProviderUsage _usage = new(kind);
    private bool _streaming;

    public bool IsComplete { get; private set; }

    internal void Read(JsonElement frame, bool streaming, string? eventName = null)
    {
        if (frame.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected a JSON object in the provider response.");
        _streaming = streaming;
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
        _usage.Report(onUsage);
        var stop = string.IsNullOrWhiteSpace(_stop) ? null : _stop.Trim().ToLowerInvariant().Replace('-', '_');
        if (!IsComplete && !(kind == ProviderKind.ChatCompletions && stop != null))
            throw new InvalidDataException("The provider stream ended before the reply was complete.");
        if (stop is "length" or "max_tokens" or "max_output_tokens" or "model_context_window_exceeded")
            throw new InvalidDataException("The model reached its output limit. Reduce the request or increase the output budget.");
        if (stop is "content_filter" or "error" or "incomplete" or "failed" or "cancelled" or "canceled" or "in_progress"
            or "aborted" or "insufficient_system_resource" or "network_error")
            throw new InvalidDataException("The provider stopped before completing the response.");
        if (_calls.Count != 0 && (stop is not (null or "tool_calls" or "tool_use" or "stop" or "end_turn") ||
            _streaming && kind == ProviderKind.Anthropic && stop == null))
            throw new InvalidDataException("The provider did not finish the tool request.");
        if (_inline != null) Emit(_inline.Finish());
        if (_calls.Count == 0 && string.IsNullOrWhiteSpace(_text.ToString()))
            throw new InvalidDataException("The model returned no visible response.");
        // Validate the entire streamed batch before the agent can persist or execute any sibling.
        bool confirmed = kind != ProviderKind.ChatCompletions || stop != null;
        var ordered = kind == ProviderKind.Responses
            ? _outputItems.Order().Where(_calls.ContainsKey).Select(i => _calls[i]) : _calls.Values;
        return new("assistant", _text.ToString(),
            ToolCalls: _calls.Count == 0 ? null : ordered.Select(call => call.ToToolCall(_streaming, confirmed)).ToArray(),
            Reasoning: _reasoning.Length > 0 && (_calls.Count == 0 || kind == ProviderKind.ChatCompletions && capture == null) ? _reasoning.ToString() : null);
    }

    private void Chat(JsonElement root)
    {
        bool reported = _usage.Read(root.Field("usage"));
        foreach (var choice in root.Items("choices"))
        {
            if (choice.Number("index") is > 0)
                continue;
            if (!reported) _usage.Read(choice.Field("usage"));
            _stop = choice.Text("finish_reason") ?? _stop;
            var delta = choice.Field("delta");
            if (delta.ValueKind != JsonValueKind.Object)
                delta = choice.Field("message");
            if (!ChatReasoning.IsThought(delta))
            {
                Append(delta.Text("content") ?? delta.Text("refusal"));
                foreach (var block in delta.Items("content"))
                    if (block.Text("type") is "text" or "output_text" && !ChatReasoning.IsThought(block))
                        Append(block.Text("text"));
            }
            var reasoning = delta.Text("reasoning_content") ?? delta.Text("reasoning");
            _reasoning.Append(reasoning);
            capture?.Chat?.Message(delta, _streaming, reasoning);

            int position = 0;
            foreach (var entry in delta.Items("tool_calls"))
            {
                var part = _chatCalls!.Read(entry, position++, _streaming);
                var call = GetCall(part.Index);
                capture?.Chat?.Tool(part.Index, entry);
                call.Id = part.Id;
                call.Name = part.Name;
                call.Arguments.Append(part.Arguments);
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
        void Fragment(string? text, bool snapshot)
        {
            int index = _outputItems.Fragment(frame, "message");
            if (frame.Text("phase") is { } phase && phase is "commentary" or "analysis")
                _privatePhases[index] = phase;
            ResponseText(index, frame.Index("content_index", 0), text, snapshot);
        }
        switch (type)
        {
            case "response.output_text.delta":
            case "response.refusal.delta":
                Fragment(frame.Text("delta"), snapshot: false);
                break;
            case "response.output_text.done":
            case "response.refusal.done":
                Fragment(frame.Text("text") ?? frame.Text("refusal"), snapshot: true);
                break;
            case "response.reasoning_summary_text.delta":
                _reasoning.Append(frame.Text("delta"));
                break;
            case "response.output_item.added":
            case "response.output_item.done":
                ResponseItem(frame.Index("output_index", -1), frame.Field("item"), announced: type == "response.output_item.added");
                break;
            case "response.function_call_arguments.delta":
                GetCall(_outputItems.Fragment(frame, "function_call")).Arguments.Append(frame.Text("delta"));
                break;
            case "response.function_call_arguments.done":
                var call = GetCall(_outputItems.Fragment(frame, "function_call"));
                if (frame.Text("name") is { Length: > 0 } name) call.Name = name;
                call.SetArguments(frame.RawValue("arguments"));
                break;
            case "response.completed":
            case "response.incomplete":
                _usage.Read(frame.Field("usage"));
                ReadResponse(frame.Field("response"));
                if (type == "response.incomplete" && _stop != "max_output_tokens")
                    _stop = "incomplete";
                IsComplete = true;
                break;
        }
    }

    private void ReadResponse(JsonElement response)
    {
        _usage.Read(response.Field("usage"));
        string? status = response.Text("status");
        if (status is not (null or "completed") ||
            response.Field("error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            response.Field("incomplete_details").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            _stop = response.Field("incomplete_details").Text("reason") == "max_output_tokens" ? "max_output_tokens" : "incomplete";
        int index = 0;
        foreach (var item in response.Items("output"))
            ResponseItem(index++, item);
        if (_text.Length == 0 && _privatePhases.Count == 0)
            Append(response.Text("output_text"));
    }

    private void ResponseItem(int index, JsonElement item, bool announced = false)
    {
        index = _outputItems.Declare(item, index);
        capture?.ResponseItem(index, item);
        if (item.Text("type") == "function_call")
        {
            var call = GetCall(index);
            if (item.Text("status") is { } status && status != "completed" && !(announced && status == "in_progress"))
                _stop = "incomplete";
            if (item.Text("call_id") is { } callId && !string.IsNullOrWhiteSpace(callId)) call.Id = callId;
            if (item.Text("name") is { Length: > 0 } name) call.Name = name;
            call.SetArguments(item.RawValue("arguments"));
        }
        else if (item.Text("type") == "message")
        {
            if (item.Text("phase") is { } phase && phase is "commentary" or "analysis")
                _privatePhases[index] = phase;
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
        var phase = _privatePhases.GetValueOrDefault(output);
        if (phase != "analysis") capture?.Text(output, part, delta);
        if (phase == null) Append(delta);
    }

    private void Anthropic(JsonElement frame, string? type, bool streaming)
    {
        if (!streaming)
        {
            _usage.Read(frame.Field("usage"));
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
                _usage.Read(frame.Field("message").Field("usage"));
                break;
            case "content_block_start":
                AnthropicBlock(index, frame.Field("content_block"));
                break;
            case "content_block_delta":
                switch (delta.Text("type"))
                {
                    case "text_delta":
                        capture?.Text(index, 0, delta.Text("text"));
                        Append(delta.Text("text"));
                        break;
                    case "input_json_delta":
                        GetCall(index).Arguments.Append(delta.Text("partial_json"));
                        break;
                    case "thinking_delta":
                        capture?.Thinking(index, delta.Text("thinking"));
                        _reasoning.Append(delta.Text("thinking"));
                        break;
                    case "signature_delta":
                        capture?.Signature(index, delta.Text("signature"));
                        break;
                }
                break;
            case "message_delta":
                _usage.Read(frame.Field("usage"));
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
                capture?.Text(index, 0, block.Text("text"));
                Append(block.Text("text"));
                break;
            case "thinking":
                capture?.Thinking(index, block.Text("thinking"));
                capture?.Signature(index, block.Text("signature"));
                _reasoning.Append(block.Text("thinking"));
                break;
            case "redacted_thinking":
                capture?.Redacted(index, block.Text("data"));
                break;
        }
    }

    private void Append(string? text)
    {
        if (!string.IsNullOrEmpty(text)) Emit(_inline?.Feed(text) ?? text);
    }

    private void Emit(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        _text.Append(text);
        onText(text);
    }

    private Call GetCall(int index)
    {
        if (_calls.TryGetValue(index, out var existing))
            return existing;
        if (_calls.Count >= 128)
            throw new InvalidDataException("The provider requested too many tools in one reply.");
        capture?.Tool(index);
        return _calls[index] = new();
    }

    private sealed class Call
    {
        public string Id = "";
        public string Name = "";
        public string? InitialInput;
        public readonly StringBuilder Arguments = new();

        private static bool NoArguments(string? value) =>
            string.IsNullOrWhiteSpace(value) || value.AsSpan().Trim().SequenceEqual("null");

        public void SetArguments(string? complete)
        {
            if (!NoArguments(complete))
                Arguments.Clear().Append(complete);
        }

        public ToolCall ToToolCall(bool streaming, bool confirmed)
        {
            string args = Arguments.Length == 0 ? InitialInput ?? "" : Arguments.ToString();
            if (streaming)
            {
                if (string.IsNullOrWhiteSpace(Name) || !confirmed && NoArguments(args))
                    throw new InvalidDataException("The stream ended before the provider confirmed the tool request.");
                if (NoArguments(args))
                    args = "{}";
                else
                {
                    try
                    {
                        using var input = JsonDocument.Parse(args);
                        if (input.RootElement.ValueKind != JsonValueKind.Object)
                            throw new InvalidDataException("The provider streamed tool input that was not a JSON object.");
                    }
                    catch (JsonException)
                    {
                        throw new InvalidDataException("The provider streamed incomplete or malformed tool arguments.");
                    }
                }
            }
            return new(Id, Name, args.Length == 0 ? "{}" : args);
        }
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

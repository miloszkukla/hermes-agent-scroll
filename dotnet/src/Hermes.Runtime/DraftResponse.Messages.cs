using System.Text.Json;

namespace Hermes.Runtime;

internal sealed partial class DraftResponse
{
    private bool _started, _item, _part, _partDone, _itemDone, _textDone;
    private string? _itemId;
    private long? _sequence;

    private void Responses(JsonElement frame, bool streaming)
    {
        Require(!_complete);
        if (!streaming)
        {
            Response(frame, completed: true);
            return;
        }
        if (!Empty(frame.Field("sequence_number")))
        {
            long? next = frame.Number("sequence_number");
            Require(next != null && (_sequence == null || next > _sequence));
            _sequence = next;
        }
        Zero(frame, "output_index");
        Zero(frame, "content_index");
        Stable(frame.Field("item_id"), ref _itemId);
        Stable(frame.Field("response_id"), ref _id);
        string? type = frame.Text("type");
        switch (type)
        {
            case "response.created":
            case "response.in_progress":
            case "response.completed":
                Fields(frame, "type", "sequence_number", "response", "usage", "service_tier");
                if (type != "response.completed")
                {
                    Require(!_item && !_part && !_snapshot && _text.Length == 0 &&
                        (type != "response.created" || !_started));
                    _started = true;
                }
                Response(frame.Field("response"), completed: type == "response.completed");
                break;
            case "response.output_item.added":
            case "response.output_item.done":
                Fields(frame, "type", "sequence_number", "response_id", "output_index", "item_id", "item");
                if (type == "response.output_item.added")
                {
                    Require(!_item && !_part && !_snapshot && _text.Length == 0);
                    _item = true;
                    ResponseItem(frame.Field("item"), added: true);
                }
                else
                {
                    Require(!_itemDone && (!_part || _partDone));
                    _itemDone = true;
                    ResponseItem(frame.Field("item"), added: false);
                }
                break;
            case "response.content_part.added":
            case "response.content_part.done":
                Fields(frame, "type", "sequence_number", "response_id", "output_index", "content_index", "item_id", "part");
                string part = ResponsePart(frame.Field("part"));
                if (type == "response.content_part.added")
                {
                    Require(!_part && !_snapshot && _text.Length == 0 && part.Length == 0);
                    _part = true;
                }
                else
                {
                    Require(!_partDone && !_itemDone);
                    _partDone = true;
                    Snapshot(part);
                }
                break;
            case "response.output_text.delta":
                Fields(frame, "type", "sequence_number", "response_id", "output_index", "content_index",
                    "item_id", "delta", "logprobs", "obfuscation");
                Append(frame.Text("delta"));
                break;
            case "response.output_text.done":
                Fields(frame, "type", "sequence_number", "response_id", "output_index", "content_index",
                    "item_id", "text", "logprobs");
                Require(!_textDone && !_partDone && !_itemDone);
                _textDone = true;
                Snapshot(frame.Text("text"));
                break;
            default:
                throw new InvalidDataException();
        }
    }

    private void Response(JsonElement response, bool completed)
    {
        Fields(response, "id", "model", "object", "created_at", "completed_at", "status", "service_tier", "usage",
            "output", "output_text", "reasoning", "instructions", "temperature", "text", "max_output_tokens",
            "parallel_tool_calls", "max_tool_calls", "tools", "tool_choice", "top_p", "top_logprobs", "store",
            "metadata", "truncation", "user", "prompt_cache_key", "prompt_cache_retention", "background", "billing",
            "safety_identifier", "frequency_penalty", "presence_penalty");
        Identity(response);
        NoItems(response.Field("tools"));
        // Some Responses endpoints include an effort setting even with no reasoning requested.
        if (!Empty(response.Field("reasoning"))) Fields(response.Field("reasoning"), "effort");
        if (!completed)
        {
            Require(response.Text("status") is "in_progress" or "queued" && Empty(response.Field("output_text")));
            NoItems(response.Field("output"));
            return;
        }
        Require(response.Text("status") == "completed" && (!_item || _itemDone) && (!_part || _partDone));
        ResponseItem(Single(response.Field("output")), added: false);
        if (!Empty(response.Field("output_text"))) Snapshot(response.Text("output_text"));
        _complete = true;
    }

    private void ResponseItem(JsonElement item, bool added)
    {
        Fields(item, "id", "type", "status", "role", "content", "phase");
        Require(item.Text("type") == "message");
        Assistant(item);
        Stable(item.Field("id"), ref _itemId);
        if (!Empty(item.Field("status"))) Require(item.Text("status") == (added ? "in_progress" : "completed"));
        if (added) NoItems(item.Field("content"));
        else Snapshot(ResponsePart(Single(item.Field("content"))));
    }

    private static string ResponsePart(JsonElement part)
    {
        Fields(part, "type", "text", "annotations", "logprobs");
        Require(part.Text("type") == "output_text");
        NoItems(part.Field("annotations"));
        return part.Text("text") ?? throw new InvalidDataException();
    }

    private void Anthropic(JsonElement frame, bool streaming)
    {
        Require(!_complete);
        if (!streaming)
        {
            AnthropicMessage(frame, start: false);
            _complete = true;
            return;
        }
        Zero(frame, "index");
        switch (frame.Text("type"))
        {
            case "ping":
                Fields(frame, "type");
                break;
            case "message_start":
                Fields(frame, "type", "message");
                Require(!_started);
                _started = true;
                AnthropicMessage(frame.Field("message"), start: true);
                break;
            case "content_block_start":
                Fields(frame, "type", "index", "content_block");
                Require(_started && !_part);
                _part = true;
                AnthropicText(frame.Field("content_block"));
                break;
            case "content_block_delta":
                Fields(frame, "type", "index", "delta");
                Require(_part && !_partDone);
                var chunk = frame.Field("delta");
                Fields(chunk, "type", "text");
                Require(chunk.Text("type") == "text_delta");
                Append(chunk.Text("text"));
                break;
            case "content_block_stop":
                Fields(frame, "type", "index");
                Require(_part && !_partDone);
                _partDone = true;
                break;
            case "message_delta":
                Fields(frame, "type", "delta", "usage");
                var end = frame.Field("delta");
                Fields(end, "stop_reason");
                Require(_partDone && !_itemDone && end.Text("stop_reason") == "end_turn");
                _itemDone = true;
                break;
            case "message_stop":
                Fields(frame, "type", "usage");
                Require(_itemDone);
                _complete = true;
                break;
            default:
                throw new InvalidDataException();
        }
    }

    private void AnthropicMessage(JsonElement message, bool start)
    {
        Fields(message, "type", "id", "model", "role", "content", "usage", "stop_reason");
        Require(message.Text("type") == "message");
        Assistant(message);
        Identity(message);
        if (start)
        {
            Require(Empty(message.Field("stop_reason")));
            NoItems(message.Field("content"));
        }
        else
        {
            Require(message.Text("stop_reason") == "end_turn");
            AnthropicText(Single(message.Field("content")));
        }
    }

    private void AnthropicText(JsonElement block)
    {
        Fields(block, "type", "text", "citations");
        Require(block.Text("type") == "text");
        NoItems(block.Field("citations"));
        Append(block.Text("text"));
    }
}

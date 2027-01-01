using System.Text.Json;
using Hermes.Core;

namespace Hermes.Runtime;

/// <summary>A draft has exactly one dispatch and can settle only consistent terminal counters.</summary>
internal sealed class DraftUsage(ProviderKind kind)
{
    private long? _input, _output, _read, _created;
    private string? _tier;
    private bool _observed, _invalid, _terminal;

    internal bool Dispatched { get; set; }
    internal bool Hidden { get; private set; }
    internal bool Ambiguous => _invalid || _observed && !_terminal;
    internal void Invalidate() => _invalid = true;

    internal TokenUsage Result()
    {
        if (Ambiguous || !_terminal) return new(0, 0) { Tier = new("normal", null, true) };
        long input = _input!.Value;
        if (kind == ProviderKind.Anthropic) input += (_read ?? 0) + (_created ?? 0);
        return new(input, _output!.Value, _read ?? 0) { Tier = new("normal", _tier) };
    }

    internal void Observe(JsonElement frame, bool streaming, bool failed)
    {
        try
        {
            string? type = frame.Text("type");
            bool terminal = failed || !streaming || frame.Field("error").ValueKind == JsonValueKind.Object ||
                type == "error" || kind switch
                {
                    ProviderKind.ChatCompletions => frame.Field("choices") is { ValueKind: JsonValueKind.Array } choices &&
                        (choices.GetArrayLength() == 0 || choices.EnumerateArray().Any(c => c.Text("finish_reason") != null)),
                    ProviderKind.Responses => type is "response.completed" or "response.failed" or "response.incomplete",
                    ProviderKind.Anthropic => type == "message_stop" ||
                        type == "message_delta" && frame.Field("delta").Text("stop_reason") != null,
                    _ => false
                };

            Inspect(frame);
            Inspect(frame.Field("error"));
            Inspect(frame.Field("response"));
            Inspect(frame.Field("response").Field("error"));
            Inspect(frame.Field("message"));
            foreach (var choice in frame.Items("choices")) Inspect(choice);

            void Inspect(JsonElement owner)
            {
                Tier(owner.Field("service_tier"));
                var usage = owner.Field("usage");
                if (usage.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return;
                _observed = true;
                if (usage.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
                Tier(usage.Field("service_tier"));
                if (kind == ProviderKind.Anthropic) Tier(usage.Field("speed"));
                Read(usage, terminal);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException)
        {
            _invalid = true;
        }
    }

    private void Tier(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return;
        var name = value.GetString()?.Trim().ToLowerInvariant();
        if (name is not ("normal" or "default" or "standard" or "priority" or "fast" or "ultrafast" or
            "flex" or "auto" or "batch" or "scale") || _tier != null && _tier != name)
            throw new InvalidDataException();
        _tier = name;
    }

    private static void Merge(ref long? total, long? value)
    {
        if (value == null) return;
        if (total != null && total != value) throw new InvalidDataException();
        total = value;
    }

    private static long? Count(JsonElement item, params ReadOnlySpan<string> keys)
    {
        long? total = null;
        foreach (var key in keys)
        {
            var field = item.Field(key);
            if (field.ValueKind == JsonValueKind.Undefined) continue;
            if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out long value) || value is < 0 or > int.MaxValue)
                throw new InvalidDataException();
            Merge(ref total, value);
        }
        return total;
    }

    private static JsonElement Detail(JsonElement item, string key)
    {
        var detail = item.Field(key);
        if (detail.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.Object))
            throw new InvalidDataException();
        return detail;
    }

    private void Read(JsonElement usage, bool terminal)
    {
        bool anthropic = kind == ProviderKind.Anthropic;
        var input = Count(usage, "input_tokens", "prompt_tokens");
        var output = Count(usage, "output_tokens", "completion_tokens");
        var read = Count(usage, "cache_read_input_tokens", "prompt_cache_hit_tokens", "cached_tokens");
        var created = Count(usage, "cache_creation_input_tokens", "cache_write_tokens");
        var reasoning = Count(usage, "reasoning_tokens", "thinking_tokens");
        Merge(ref reasoning, Count(Detail(usage, "output_tokens_details"), "reasoning_tokens", "thinking_tokens"));
        Merge(ref reasoning, Count(Detail(usage, "completion_tokens_details"), "reasoning_tokens", "thinking_tokens"));
        Hidden |= reasoning > 0;
        foreach (var key in new[] { "input_tokens_details", "prompt_tokens_details" })
        {
            var detail = Detail(usage, key);
            Merge(ref read, Count(detail, "cached_tokens", "cache_read_input_tokens"));
            Merge(ref created, Count(detail, "cache_creation_input_tokens", "cache_write_tokens"));
        }
        var creation = Detail(usage, "cache_creation");
        var brief = Count(creation, "ephemeral_5m_input_tokens");
        var extended = Count(creation, "ephemeral_1h_input_tokens");
        if (brief != null || extended != null) Merge(ref created, (brief ?? 0) + (extended ?? 0));

        // Chat and Responses counters are complete snapshots. Anthropic supplies
        // input at message_start, then a cumulative output count at message_delta.
        if (input == null && output == null || !anthropic && (input == null || output == null))
            throw new InvalidDataException();
        Merge(ref _input, input);
        Merge(ref _read, read);
        Merge(ref _created, created);
        if (anthropic && !_terminal && output != null && (_output == null || output >= _output)) _output = output;
        else Merge(ref _output, output);
        long cache = (_read ?? 0) + (_created ?? 0);
        long? total = _input + (anthropic ? cache : 0);
        if (total > int.MaxValue || cache > total || reasoning > _output ||
            Count(usage, "total_tokens") is { } reported && reported != total + _output)
            throw new InvalidDataException();
        if (!terminal) return;
        if (_input == null || output == null) throw new InvalidDataException();
        _terminal = true;
    }
}

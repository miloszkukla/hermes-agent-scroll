using System.Text.Json;
using Hermes.Core;

namespace Hermes.Runtime;

/// <summary>One physical generation. Chat and Responses send snapshots, Anthropic sends partial updates.</summary>
internal sealed class ProviderUsage(ProviderKind kind)
{
    private long _input, _output, _read, _created;
    private bool _reported;

    internal void Report(Action<TokenUsage>? callback)
    {
        if (!_reported || callback == null) return;
        long input = kind == ProviderKind.Anthropic ? _input + _read + _created : _input;
        callback(new(input, _output, _read));
    }

    // Account before decoding text or tools so exceptions in the same frame
    // cannot discard reported counts. Only opted-in requests inspect failed
    // envelopes and nonterminal Responses or Anthropic usage updates.
    internal void Observe(JsonElement frame, string? type, bool streaming, bool includePartial)
    {
        if (includePartial) Read(frame.Field("error").Field("usage"));
        switch (kind)
        {
            case ProviderKind.ChatCompletions:
                if (Read(frame.Field("usage"))) break;
                foreach (var choice in frame.Items("choices"))
                {
                    if (choice.Number("index") is > 0) continue;
                    Read(choice.Field("usage"));
                    break;
                }
                break;
            case ProviderKind.Responses:
                if (!streaming || includePartial || type is "response.completed" or "response.incomplete")
                {
                    Read(frame.Field("usage"));
                    if (streaming || includePartial) Read(frame.Field("response").Field("usage"));
                }
                break;
            case ProviderKind.Anthropic:
                if (!streaming || includePartial || type == "message_delta") Read(frame.Field("usage"));
                if (includePartial || streaming && type == "message_start") Read(frame.Field("message").Field("usage"));
                break;
        }
    }

    private bool Read(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object) return false;
        if (kind == ProviderKind.Anthropic) return Partial(usage);
        if (!Counted(usage)) return false;

        bool chat = kind == ProviderKind.ChatCompletions;
        long input = chat
            ? First(usage.Number("prompt_tokens"), usage.Number("input_tokens"))
            : First(usage.Number("input_tokens"), usage.Number("prompt_tokens"));
        long output = chat
            ? First(usage.Number("completion_tokens"), usage.Number("output_tokens"))
            : First(usage.Number("output_tokens"), usage.Number("completion_tokens"));
        var prompt = usage.Field("prompt_tokens_details");
        var request = usage.Field("input_tokens_details");
        long read = chat
            ? First(prompt.Number("cached_tokens"), request.Number("cached_tokens"), usage.Number("cache_read_input_tokens"),
                usage.Number("prompt_cache_hit_tokens"), usage.Number("cached_tokens"))
            : First(request.Number("cached_tokens"), prompt.Number("cached_tokens"), usage.Number("cache_read_input_tokens"));

        // Chat totals normally include the cache. Some proxies report a separate bucket. Require
        // exact arithmetic and exclude totals equally explained by hidden reasoning tokens.
        if (chat && usage.Number("total_tokens") is { } total)
        {
            long writes = First(prompt.Number("cache_write_tokens"), prompt.Number("cache_creation_input_tokens"),
                usage.Number("cache_creation_input_tokens"), usage.Number("cache_write_tokens"));
            long reasoning = First(usage.Field("output_tokens_details").Number("reasoning_tokens"),
                usage.Field("completion_tokens_details").Number("reasoning_tokens"),
                usage.Field("output_tokens_details").Number("thinking_tokens"));
            decimal cache = (decimal)read + writes;
            if (cache > 0 && cache != reasoning && total == cache + input + output)
                input = total - output;
        }

        if (input > long.MaxValue - output) return false;
        _input = input;
        _output = output;
        _read = read;
        _reported = true;
        return true;
    }

    private bool Partial(JsonElement usage)
    {
        var input = usage.Number("input_tokens") ?? usage.Number("prompt_tokens");
        var output = usage.Number("output_tokens") ?? usage.Number("completion_tokens");
        var read = usage.Number("cache_read_input_tokens") ?? usage.Field("input_tokens_details").Number("cached_tokens")
            ?? usage.Field("prompt_tokens_details").Number("cached_tokens");
        var created = usage.Number("cache_creation_input_tokens");
        if (input == null && output == null && read == null && created == null) return false;
        if ((decimal)(input ?? _input) + (output ?? _output) + (read ?? _read) + (created ?? _created) > long.MaxValue)
            return false;
        _input = input ?? _input;
        _output = output ?? _output;
        _read = read ?? _read;
        _created = created ?? _created;
        _reported = true;
        return true;
    }

    private static readonly string[] Counters = ["prompt_tokens", "input_tokens", "completion_tokens", "output_tokens"];

    private static bool Counted(JsonElement usage)
    {
        bool counted = false;
        foreach (var name in Counters)
        {
            if (usage.Field(name).ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
            if (usage.Number(name) == null) return false;
            counted = true;
        }
        return counted;
    }

    private static long First(params ReadOnlySpan<long?> candidates)
    {
        foreach (var value in candidates)
            if (value is > 0)
                return value.Value;
        return 0;
    }
}

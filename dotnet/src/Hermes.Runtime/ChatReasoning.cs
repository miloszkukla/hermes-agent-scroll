using System.Text;
using System.Text.Json;
using Payload = System.Collections.Generic.Dictionary<string, object>;

namespace Hermes.Runtime;

/// <summary>Chat Completions replay fields with a distinct contract for each supported origin.</summary>
internal sealed class ChatReasoning
{
    [Flags]
    private enum Fields { None = 0, Signature = 1, Details = 2, Echo = 4, Padding = 8, Mistral = 16, Native = 32 }

    private readonly Fields _fields;
    private readonly Func<int, bool> _reserve;
    private readonly Dictionary<int, object> _tools = [];
    private readonly List<Detail> _details = [];
    private readonly StringBuilder _reasoning = new();
    private object? _signature;
    private bool _invalidThinking;

    private ChatReasoning(Fields fields, Func<int, bool> reserve) => (_fields, _reserve) = (fields, reserve);

    internal static ChatReasoning? For(ProviderOptions options, Func<int, bool> reserve)
    {
        var fields = Supported(options);
        return fields == Fields.None ? null : new(fields, reserve);
    }

    internal static bool RequiresPadding(ProviderOptions options) => Supported(options).HasFlag(Fields.Padding);

    private static Fields Supported(ProviderOptions options)
    {
        var uri = new Uri(options.BaseUrl);
        if (uri.Scheme != "https" || !uri.IsDefaultPort) return Fields.None;
        if (MistralWire.Matches(uri))
            return uri.AbsolutePath == "/openai" || uri.AbsolutePath.StartsWith("/openai/", StringComparison.Ordinal)
                ? Fields.Mistral : Fields.Mistral | Fields.Native;
        switch (uri.IdnHost.TrimEnd('.'))
        {
            case "generativelanguage.googleapis.com":
            case "aiplatform.googleapis.com":
                return Fields.Signature;
            case "api.deepseek.com":
            case "api.moonshot.cn":
            case "api.moonshot.ai":
            case "api.kimi.com":
            case "api.xiaomimimo.com":
                return Fields.Echo | Fields.Padding;
            case "openrouter.ai":
            case "inference-api.nousresearch.com":
            case "ai-gateway.vercel.sh":
            case "api.kilo.ai":
                var model = options.Model.ToLowerInvariant();
                var fields = Fields.Details | Fields.Echo;
                if (model.Contains("gemini") || model.Contains("gemma")) fields |= Fields.Signature;
                if (model.Contains("deepseek") || model.Contains("mimo") || model.Contains("stealth/missingno"))
                    fields |= Fields.Padding;
                return fields;
            case "api.novita.ai":
            case "api.minimax.io":
            case "api.minimaxi.com":
                return Fields.Details | Fields.Echo;
            default:
                return Fields.None;
        }
    }

    internal static bool IsThought(JsonElement delta)
    {
        var extra = delta.Field("extra_content");
        return extra.Field("google").Field("thought").ValueKind == JsonValueKind.True ||
            extra.Field("thought").ValueKind == JsonValueKind.True;
    }

    internal void Message(JsonElement delta, bool streaming, string? reasoning)
    {
        if (_fields.HasFlag(Fields.Mistral))
        {
            if (!_invalidThinking && !MistralWire.ReadThinking(delta, reasoning, _reserve, _reasoning))
                _invalidThinking = true;
            return;
        }
        if (_fields.HasFlag(Fields.Echo) && !string.IsNullOrEmpty(reasoning) && _reserve(reasoning.Length))
            _reasoning.Append(reasoning);
        if (Signature(delta, nested: true) is { } signature)
            _signature = signature;
        if (_fields.HasFlag(Fields.Details))
            foreach (var detail in delta.Items("reasoning_details"))
                AppendDetail(detail, streaming);
    }

    internal void Tool(int index, JsonElement tool)
    {
        if (Signature(tool, nested: false) is { } signature)
            _tools[index] = signature;
    }

    private object? Signature(JsonElement source, bool nested)
    {
        if (!_fields.HasFlag(Fields.Signature)) return null;
        var extra = source.Field("extra_content");
        string? value = extra.Field("google").Text("thought_signature");
        if (!string.IsNullOrWhiteSpace(value)) nested = true;
        else value = extra.Text("thought_signature");
        if (string.IsNullOrWhiteSpace(value) || !_reserve(64 + value.Length)) return null;
        var signature = new { thought_signature = value };
        return nested ? new { google = signature } : signature;
    }

    private sealed class Detail(string type, string key)
    {
        internal readonly string Type = type;
        internal readonly Payload Data = new() { ["type"] = type };
        internal readonly StringBuilder Text = new();

        internal Payload Finish()
        {
            Data[key] = Text.ToString();
            return Data;
        }
    }

    private void AppendDetail(JsonElement source, bool streaming)
    {
        string? type = source.Text("type");
        string? key = type switch
        {
            "reasoning.text" => "text",
            "reasoning.summary" => "summary",
            "reasoning.encrypted" => "data",
            _ => null
        };
        if (key == null || type == null) return;
        var value = source.Text(key);
        long? index = source.Number("index");
        var id = source.Text("id");
        Detail? last = streaming && _details.Count != 0 ? _details[^1] : null;
        // A provider can stream one word at a time and send the signature only on its final delta.
        bool merge = last?.Type == type && key != "data" &&
            (index == null || !last.Data.TryGetValue("index", out var oldIndex) || index == (long)oldIndex) &&
            (string.IsNullOrEmpty(id) || !last.Data.TryGetValue("id", out var oldId) || id == (string)oldId);
        Detail current;
        if (merge)
            current = last!;
        else
        {
            if (value == null || key == "data" && value.Length == 0 || !_reserve(256)) return;
            current = new(type, key);
            _details.Add(current);
        }
        if (value != null && _reserve(value.Length)) current.Text.Append(value);
        if (index.HasValue) current.Data.TryAdd("index", index.Value);
        foreach (var name in Metadata)
            if (!current.Data.ContainsKey(name) && source.Text(name) is { Length: > 0 } text && _reserve(text.Length))
                current.Data[name] = text;
    }

    private static readonly string[] Metadata = ["id", "format", "signature"];

    internal sealed class Replay(Payload fields, object?[] signatures, bool nativeThinking)
    {
        internal void Apply(Payload wire, Payload[] tools)
        {
            if (tools.Length != signatures.Length) return;
            foreach (var field in fields)
                if (nativeThinking && field.Key == "reasoning_content")
                    wire["content"] = MistralWire.WithThinking(wire["content"], (string)field.Value);
                else
                    wire[field.Key] = field.Value;
            for (int i = 0; i < tools.Length; i++)
                if (signatures[i] is { } signature)
                    tools[i]["extra_content"] = signature;
        }
    }

    internal Replay? Build(IEnumerable<int> order)
    {
        if (_invalidThinking) return null;
        var fields = new Payload();
        if (_signature != null) fields["extra_content"] = _signature;
        if (_details.Count != 0) fields["reasoning_details"] = _details.Select(item => item.Finish()).ToArray();
        var reasoning = _reasoning.ToString();
        if (!string.IsNullOrWhiteSpace(reasoning))
            fields["reasoning_content"] = reasoning;
        if (fields.Count == 0 && _tools.Count == 0) return null;
        return new(fields, order.Select(index => _tools.GetValueOrDefault(index)).ToArray(), _fields.HasFlag(Fields.Native));
    }
}

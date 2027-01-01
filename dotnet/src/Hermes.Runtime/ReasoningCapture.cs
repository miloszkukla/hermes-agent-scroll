using System.Text;
using System.Text.Json;

namespace Hermes.Runtime;

/// <summary>Allowlisted provider output fields for one in-flight tool batch. Never serialize this object as chat data.</summary>
internal sealed class ReasoningCapture
{
    private enum Route { Signed, DeepSeek, Kimi, Responses, Chat }

    private sealed class Block(string type)
    {
        internal readonly string Type = type;
        internal readonly StringBuilder Thinking = new();
        internal readonly StringBuilder Signature = new();
        internal readonly SortedDictionary<int, StringBuilder> Text = [];
        internal string? Sealed;
        internal string? Phase;
        internal List<object>? Summary;
    }

    private readonly SortedDictionary<int, Block> _blocks = [];
    private readonly Route _route;
    private readonly int _limit;
    private bool _hasState, _overflow;
    internal int Characters { get; private set; }
    internal ChatReasoning? Chat { get; private set; }

    private ReasoningCapture(Route route, int limit) => (_route, _limit) = (route, limit);

    internal static ReasoningCapture? For(ProviderOptions options, int limit)
    {
        if (options.Kind == ProviderKind.Responses) return new(Route.Responses, limit);
        if (options.Kind == ProviderKind.ChatCompletions)
        {
            var capture = new ReasoningCapture(Route.Chat, limit);
            capture.Chat = ChatReasoning.For(options, capture.Reserve);
            return capture.Chat == null ? null : capture;
        }
        if (options.Kind != ProviderKind.Anthropic) return null;
        var endpoint = new Uri(options.BaseUrl);
        if (endpoint.Scheme != "https" || !endpoint.IsDefaultPort) return null;
        return endpoint.IdnHost.TrimEnd('.') switch
        {
            "api.anthropic.com" or "api.minimax.io" or "api.minimaxi.com" => new(Route.Signed, limit),
            "api.deepseek.com" when endpoint.AbsolutePath.Split('/').Contains("anthropic") => new(Route.DeepSeek, limit),
            "api.kimi.com" or "api.moonshot.cn" or "api.moonshot.ai" => new(Route.Kimi, limit),
            _ => null
        };
    }

    private bool Reserve(int amount)
    {
        if (_overflow || amount > _limit - Characters)
        {
            _overflow = true;
            return false;
        }
        Characters += amount;
        return true;
    }

    private Block? Get(int index, string type)
    {
        if (_blocks.TryGetValue(index, out var item))
        {
            if (item.Type != type)
                throw new InvalidDataException("The provider changed the type of a streamed content block.");
            return item;
        }
        return Reserve(256) ? _blocks[index] = new(type) : null;
    }

    internal void Tool(int index) => Get(index, "tool");

    internal void Text(int index, int part, string? value)
    {
        if (string.IsNullOrEmpty(value) || !Reserve(value.Length) || Get(index, "text") is not { } item) return;
        if (!item.Text.TryGetValue(part, out var content))
        {
            if (!Reserve(64)) return;
            item.Text[part] = content = new();
        }
        content.Append(value);
    }

    internal void Thinking(int index, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        _hasState |= _route is Route.Kimi or Route.DeepSeek;
        if (Reserve(value.Length)) Get(index, "thinking")?.Thinking.Append(value);
    }

    internal void Signature(int index, string? signature)
    {
        if (string.IsNullOrEmpty(signature)) return;
        _hasState |= _route != Route.DeepSeek;
        if (Reserve(signature.Length)) Get(index, "thinking")?.Signature.Append(signature);
    }

    internal void Redacted(int index, string? data)
    {
        if (string.IsNullOrWhiteSpace(data) || _route == Route.DeepSeek) return;
        _hasState = true;
        if (Reserve(data.Length) && Get(index, "redacted") is { } item) item.Sealed = data;
    }

    internal void ResponseItem(int index, JsonElement source)
    {
        if (source.Text("type") == "message" && source.Text("phase") is "commentary" or "final_answer" &&
            Get(index, "text") is { } message)
            message.Phase = source.Text("phase");
        if (source.Text("type") != "reasoning" || source.Text("encrypted_content") is not { } data ||
            string.IsNullOrWhiteSpace(data))
            return;
        _hasState = true;
        if (Get(index, "reasoning") is not { } item || item.Sealed == data || !Reserve(data.Length)) return;
        item.Sealed = data;
        item.Summary = [];
        foreach (var part in source.Items("summary"))
        {
            if (part.Text("type") != "summary_text" || part.Text("text") is not { } text) continue;
            if (!Reserve(text.Length + 32)) return;
            item.Summary.Add(new { type = "summary_text", text });
        }
    }

    internal ToolReplay.Batch? Build(IEnumerable<int> responseOrder, int expectedTools)
    {
        if (!_hasState && Chat == null) return null;
        if (_overflow)
            throw new InvalidDataException("The provider returned too much private tool replay data to continue safely.");

        if (Chat != null)
            return Chat.Build(_blocks.Keys) is { } batch ? new() { Chat = batch } : null;
        int tool = 0;
        var result = new List<ToolReplay.Part>();
        foreach (int index in _route == Route.Responses ? responseOrder : _blocks.Keys)
        {
            if (!_blocks.TryGetValue(index, out var item)) continue;
            switch (item.Type)
            {
                case "tool":
                    result.Add(new(null, tool++));
                    break;
                case "thinking":
                    var thinking = item.Thinking.ToString();
                    if (item.Signature.Length != 0 && _route != Route.DeepSeek)
                        result.Add(new(new { type = "thinking", thinking, signature = item.Signature.ToString() }));
                    else if (item.Signature.Length == 0 && _route is Route.DeepSeek or Route.Kimi)
                        result.Add(new(new { type = "thinking", thinking }));
                    break;
                case "redacted":
                    result.Add(new(new { type = "redacted_thinking", data = item.Sealed }));
                    break;
                case "reasoning":
                    result.Add(new(new { type = "reasoning", encrypted_content = item.Sealed, summary = item.Summary }));
                    break;
                case "text" when item.Text.Count > 0:
                    if (_route != Route.Responses)
                    {
                        result.Add(new(new { type = "text", text = item.Text[0].ToString() }));
                        break;
                    }
                    var content = item.Text.Values.Select(value => new { type = "output_text", text = value.ToString() }).ToArray();
                    var message = new Dictionary<string, object> { ["type"] = "message", ["role"] = "assistant", ["content"] = content };
                    if (item.Phase != null) message["phase"] = item.Phase;
                    result.Add(new(message));
                    break;
            }
        }
        return tool == expectedTools ? new() { Blocks = result } : null;
    }
}

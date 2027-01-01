using System.Text.Json;

namespace Hermes.Runtime;

/// <summary>Correlates Responses events within one physical reply. A call ID is stronger than an item ID or index.</summary>
internal sealed class ResponseSequence
{
    private sealed class Item(int ordinal, string type, int? position)
    {
        internal readonly int Ordinal = ordinal;
        internal readonly string Type = type;
        internal readonly int? Position = position;
        internal string? CallId;
        internal bool Unaddressed;
    }

    private readonly List<Item> _items = [];
    private readonly Dictionary<string, Item> _calls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Item?> _ids = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Item?> _positions = [];

    internal IEnumerable<int> Order()
    {
        // Sorting a mixture of indexed and unindexed items would move dependent calls past one another.
        if (_items.All(item => item.Position.HasValue))
            return _items.OrderBy(item => item.Position).Select(item => item.Ordinal);
        return _items.Select(item => item.Ordinal);
    }

    internal int Declare(JsonElement item, int index) =>
        Resolve(item.Text("type") ?? "", item.Text("id"), item.Text("call_id"), index, fragment: false);

    internal int Fragment(JsonElement frame, string type) =>
        Resolve(type, frame.Text("item_id"), frame.Text("call_id"), frame.Index("output_index", -1),
            fragment: true);

    private int Resolve(string type, string? id, string? call, int index, bool fragment)
    {
        id = string.IsNullOrWhiteSpace(id) ? null : id;
        call = type == "function_call" && !string.IsNullOrWhiteSpace(call) ? call : null;
        if (id?.Length > 4096 || call?.Length > 4096)
            throw new InvalidDataException("A provider output identifier was too long.");
        Item? match = null;
        if (call != null)
            _calls.TryGetValue(call, out match);

        if (match == null && id != null && _ids.TryGetValue(id, out var identified))
        {
            if (identified == null && call == null)
                throw Ambiguous();
            if (identified?.Type == type && (call == null || identified.CallId == null))
                match = identified;
        }
        if (match == null && index >= 0 && _positions.TryGetValue(index, out var positioned))
        {
            if (positioned == null && call == null)
                throw Ambiguous();
            if (positioned?.Type == type && (call == null || positioned.CallId == null))
                match = positioned;
        }
        if (match == null && fragment && call == null && id == null && index < 0)
        {
            // Some compatible gateways omit all addresses on a single call's argument stream.
            foreach (var candidate in _items)
            {
                if (candidate.Type != type) continue;
                if (match != null) throw Ambiguous();
                match = candidate;
            }
        }
        if (match == null && (call != null || id != null || index >= 0))
        {
            // A bare first delta may acquire its address only on the done event or terminal snapshot.
            match = _items.Find(candidate => candidate.Unaddressed && candidate.Type == type);
            if (match != null) match.Unaddressed = false;
        }
        if (match == null)
        {
            if (_items.Count >= 1024)
                throw new InvalidDataException("Too many provider output items.");
            match = new Item(_items.Count, type, index < 0 ? null : index);
            match.Unaddressed = fragment && call == null && id == null && index < 0;
            _items.Add(match);
        }

        if (call != null)
        {
            match.CallId = call;
            _calls[call] = match;
        }
        // A terminal snapshot is allowed to rename an item. Never let it reassign a sibling's arguments.
        if (id != null && !_ids.TryAdd(id, match) && _ids[id] != match)
            _ids[id] = null;
        if (index >= 0 && !_positions.TryAdd(index, match) && _positions[index] != match)
            _positions[index] = null;
        if (_ids.Count > 2048 || _positions.Count > 2048)
            throw new InvalidDataException("Too many provider output identifiers.");
        return match.Ordinal;
    }

    private static InvalidDataException Ambiguous() =>
        new("The provider omitted or reused an identifier needed to match a streamed output item.");
}

using System.Text.Json;

namespace Hermes.Runtime;

/// <summary>Correlates tool fragments from OpenAI-style servers that reuse an index or rotate IDs mid-call.</summary>
internal sealed class ChatCallSequence
{
    // One response can contain at most 128 calls. Reserve adjacent slots for a reused raw position.
    private const int SlotsPerPosition = 128;
    private readonly Dictionary<int, Slot> _active = [];
    private readonly HashSet<string> _retired = new(StringComparer.Ordinal);

    internal (int Index, string Id, string Name, string? Arguments) Read(JsonElement entry, int position, bool streaming)
    {
        var function = entry.Field("function");
        var name = function.Text("name");
        var arguments = function.RawValue("arguments");
        var id = entry.Field("id") switch
        {
            { ValueKind: JsonValueKind.String } text => text.GetString(),
            { ValueKind: JsonValueKind.Number } number when number.TryGetInt64(out _) => number.GetRawText(),
            { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
            _ => throw Ambiguous()
        };
        if (string.IsNullOrWhiteSpace(id)) id = null;
        if (id?.Length > 4096 || id != null && _retired.Contains(id)) throw Ambiguous();

        int raw = entry.Index("index", -1);
        if (raw < 0 && entry.Field("index").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw Ambiguous();
        if (streaming && id != null)
        {
            foreach (var active in _active)
            {
                if (active.Value.Id != id) continue;
                if (raw >= 0 && raw != active.Key) throw Ambiguous();
                raw = active.Key;
            }
        }
        if (raw < 0)
        {
            if (streaming && position == 0 && id == null && _active.Count > 1) throw Ambiguous();
            raw = position;
        }
        if (raw > int.MaxValue / SlotsPerPosition) throw Ambiguous();
        if (!_active.TryGetValue(raw, out var slot))
            _active[raw] = slot = new(raw * SlotsPerPosition);
        else if (id != null && slot.Id.Length != 0 && slot.Id != id)
        {
            // Ollama can reuse a position for every named call. Kimi and LM Studio can rotate IDs
            // on fragments of one call. A repeated name opens a new call only after closed input.
            if (!string.IsNullOrEmpty(name) && (slot.Closed || name != slot.Name))
            {
                if (slot.Started && !slot.Closed || slot.Index % SlotsPerPosition == SlotsPerPosition - 1)
                    throw Ambiguous();
                _retired.Add(slot.Id);
                _active[raw] = slot = new(slot.Index + 1);
            }
            else if (slot.Closed || slot.Signed || HasSignature(entry))
                throw Ambiguous();
        }
        if (id != null) slot.Id = id;
        if (!string.IsNullOrEmpty(name) && name != slot.Name)
        {
            if (slot.Closed && slot.Name.Length != 0) throw Ambiguous();
            slot.Name += name;
        }
        slot.Signed |= HasSignature(entry);
        if (arguments != null) slot.Scan(arguments);
        return (slot.Index, slot.Id, slot.Name, arguments);
    }

    private static bool HasSignature(JsonElement entry)
    {
        var extra = entry.Field("extra_content");
        return !string.IsNullOrWhiteSpace(extra.Field("google").Text("thought_signature")) ||
            !string.IsNullOrWhiteSpace(extra.Text("thought_signature"));
    }

    private sealed class Slot(int index)
    {
        internal readonly int Index = index;
        internal string Id = "", Name = "";
        internal bool Signed, Started;
        internal bool Closed => Started && _depth == 0 && !_quoted;
        private int _depth;
        private bool _quoted, _escaped;

        // Only identify structural boundaries here. Finish validates each complete JSON object
        // before any call in the batch can be dispatched.
        internal void Scan(string fragment)
        {
            foreach (char ch in fragment)
            {
                if (_escaped) _escaped = false;
                else if (_quoted && ch == '\\') _escaped = true;
                else if (ch == '"') _quoted = !_quoted;
                else if (!_quoted && ch is '{' or '[')
                {
                    Started = true;
                    _depth++;
                }
                else if (!_quoted && ch is '}' or ']') _depth--;
            }
        }
    }

    private static InvalidDataException Ambiguous() =>
        new("The provider reused or omitted an identifier needed to match a streamed tool request.");
}

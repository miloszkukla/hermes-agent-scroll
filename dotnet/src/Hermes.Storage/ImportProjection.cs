using System.Text.Json;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    // One session at a time. Keep only the identity and ordering fields in memory
    // while deciding which generations to import, never a copy of every attachment.
    private sealed class ImportProjection
    {
        private readonly record struct Row(long Key, long Id, string? Uid, long Link, bool Active, DateTimeOffset? Timestamp);
        private readonly List<Row> _rows = [];
        private readonly List<long> _summaries = [];
        private readonly HashSet<string> _withdrawn = new(StringComparer.Ordinal);

        internal void Add(long key, JsonElement row)
        {
            // Validate native interruption flags before the legacy projection
            // can drop, hide or merge the row carrying them.
            if (ImportInterruption(row) != null && (String(row, "message_uid") != null ||
                Tokens(row, "display_order") != 0 || Flag(Metadata(row, "display_metadata"), "model_only")))
                throw new InvalidDataException("A native interruption must have its original display position.");
            bool active = Flag(row, "active", true);
            bool removed = !active && !Flag(row, "compacted");
            string? uid = String(row, "message_uid");
            if (string.IsNullOrEmpty(uid)) uid = null;

            // Rewinding a merged message also takes back the archived turns it
            // absorbed. A later surviving copy can explicitly restore that UID.
            void Observe(string? value)
            {
                if (string.IsNullOrEmpty(value)) return;
                if (removed) _withdrawn.Add(value);
                else _withdrawn.Remove(value);
            }

            Observe(uid);
            var absorbed = Metadata(row, "absorbed_message_uids");
            if (absorbed.ValueKind == JsonValueKind.Array)
                foreach (var member in absorbed.EnumerateArray())
                    if (member.ValueKind == JsonValueKind.String) Observe(member.GetString());
            if (removed || String(row, "role") is "system" or "developer") return;
            if (Flag(row, "_compressed_summary"))
            {
                // A summary may reuse the UID of an archived user row. Keep both
                // the original for display and the summary for model replay.
                if (active) _summaries.Add(key);
                return;
            }
            if (String(row, "display_kind") == "hidden" || Flag(Metadata(row, "display_metadata"), "model_only"))
                return;
            long id = Tokens(row, "id");
            if (id == 0) id = key;
            long slot = Tokens(row, "display_order");
            long link = !active && slot > id ? slot : 0;
            _rows.Add(new(key, id, uid, link, active, uid == null ? null : Time(row, "timestamp")));
        }

        private static JsonElement Metadata(JsonElement row, string name)
        {
            var field = Field(row, name);
            if (field.ValueKind != JsonValueKind.String) return field;
            try { return JsonElement.Parse(field.GetString()!); }
            catch (JsonException) { return default; }
        }

        internal IEnumerable<(long Key, DateTimeOffset? Earliest)> Keys()
        {
            // Legacy databases use a forward link for a verified carried copy.
            // A backward slot alone can belong to a different occurrence.
            var links = _rows.Where(r => r.Link != 0).GroupBy(r => r.Link)
                .ToDictionary(g => g.Key, g => g.First().Key);
            long Position(Row row) => links.GetValueOrDefault(row.Id, row.Key);
            // Main's UID rule gives a single surviving copy the original slot.
            // Simultaneously live occurrences stay distinct, even for equal text.
            var slots = new List<(long Position, Row Message)>(_rows.Count);
            foreach (var group in _rows.Where(r => r.Link == 0).GroupBy(r => (r.Uid, Slot: r.Uid == null ? r.Key : 0L)))
            {
                var surviving = group.Where(r => r.Active).ToArray();
                var first = group.First();
                if (surviving.Length > 1)
                {
                    foreach (var item in surviving) slots.Add((Position(item), item));
                    continue;
                }
                if (surviving.Length == 0 && first.Uid != null && _withdrawn.Contains(first.Uid)) continue;
                var chosen = surviving.Length == 0 ? first : surviving[0];
                slots.Add((Position(first), chosen with { Timestamp = group.Min(r => r.Timestamp) }));
            }

            // Place a hidden handoff just before the first retained live row
            // after it. Live rows must stay in replay order, including tools.
            var live = new Queue<Row>(slots.Where(s => s.Message.Active).Select(s => s.Message).OrderBy(r => r.Key));
            int summary = 0;
            foreach (var (_, item) in slots.OrderBy(s => s.Position))
            {
                var row = item.Active ? live.Dequeue() : item;
                while (row.Active && summary < _summaries.Count && _summaries[summary] < row.Key)
                    yield return (_summaries[summary++], null);
                yield return (row.Key, row.Timestamp);
            }
            while (summary < _summaries.Count) yield return (_summaries[summary++], null);
        }
    }

    private static IEnumerable<ImportMessage> PortableMessages(IEnumerable<JsonElement> messages)
    {
        var rows = messages.ToArray();
        var projection = new ImportProjection();
        for (int i = 0; i < rows.Length; i++) projection.Add(i + 1, rows[i]);
        foreach (var (index, earliest) in projection.Keys()) yield return new(rows[index - 1], earliest);
    }
}

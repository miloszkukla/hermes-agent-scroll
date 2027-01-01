using System.Text.Json;

namespace Hermes.Gateway;

public sealed record GatewayInboxItem(string SessionId, string JobId, string JobName, DateTimeOffset DeliveredAt,
    string Preview, bool Unread, bool Running);

/// <summary>UnreadCount covers the owner's recent inbox window, including items outside this page.</summary>
public sealed record GatewayInbox(IReadOnlyList<GatewayInboxItem> Items, int UnreadCount);

public sealed partial class GatewayClient
{
    /// <summary>List the connected profile's scheduled deliveries in the order supplied by its owner.</summary>
    public async Task<GatewayInbox> ListInboxAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        var data = await connection.RequestAsync("inbox.list", new { limit }, cancellationToken).ConfigureAwait(false);
        if (connection != _connection) throw new IOException("Gateway changed while reading the inbox.");
        try
        {
            CheckInboxObject(data);
            var rows = data.Get("items");
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > limit ||
                data.Long("unread_count") is not (>= 0 and <= 200 and { } unread))
                throw InvalidInbox();
            var items = new List<GatewayInboxItem>();
            var sessions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows.EnumerateArray())
            {
                CheckInboxObject(row);
                var id = row.String("session_id");
                if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Any(char.IsControl) || !sessions.Add(id) ||
                    row.String("job_id") is not { Length: <= 256 } jobId ||
                    row.String("job_name") is not { Length: <= 4096 } name ||
                    row.String("preview") is not { Length: <= 65536 } preview ||
                    row.Time("delivered_at") is not { } delivered || delivered < DateTimeOffset.UnixEpoch)
                    throw InvalidInbox();
                items.Add(new GatewayInboxItem(id, jobId, name, delivered, preview,
                    InboxFlag(row, "unread"), InboxFlag(row, "running")));
            }
            if (items.Count(item => item.Unread) > unread) throw InvalidInbox();
            return new GatewayInbox(items, (int)unread);
        }
        catch (InvalidOperationException) { throw InvalidInbox(); }
    }

    /// <summary>Set a delivery's shared read state. Returns the acknowledged unread flag.</summary>
    public async Task<bool> SetInboxReadAsync(string sessionId, bool read = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (sessionId.Length > 256 || sessionId.Any(char.IsControl))
            throw new ArgumentException("Invalid gateway session ID.", nameof(sessionId));
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        var data = await connection.RequestAsync("inbox.read", new { session_id = sessionId, read }, cancellationToken)
            .ConfigureAwait(false);
        if (connection != _connection) throw new IOException("Gateway changed while updating the inbox. Refresh to check the result.");
        try
        {
            CheckInboxObject(data);
            var unread = InboxFlag(data, "unread");
            if (data.String("session_id") != sessionId || unread == read) throw InvalidInbox();
            return unread;
        }
        catch (InvalidOperationException) { throw InvalidInbox(); }
    }

    void CheckInboxObject(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            data.Get("profile_id").ValueKind != JsonValueKind.Undefined && data.String("profile_id") != ProfileId)
            throw InvalidInbox();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in data.EnumerateObject())
            if (keys.Count >= 32 || field.Name.Length > 64 || !keys.Add(field.Name)) throw InvalidInbox();
    }

    static bool InboxFlag(JsonElement row, string key) => row.Get(key).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw InvalidInbox()
    };

    static InvalidDataException InvalidInbox() => new("Invalid gateway inbox response. Refresh the inbox to check its state.");
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Hermes.Core;
using static Hermes.A2A.Protocol;

namespace Hermes.A2A;

public sealed partial class A2aTools
{
    sealed record PeerReply(string agent, string context_id, string state, string reply, bool error);

    async Task<JsonElement> RequestAsync(A2aPeer peer, string url, object? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        request.Headers.Accept.Add(new("application/json"));
        request.Headers.Add("A2A-Version", "1.0");
        if (_tokens.TryGetValue(peer.Name, out var bearer))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body != null) request.Content = JsonContent.Create(body, options: Settings.Json);
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException("A2A endpoint refused the request.", null, response.StatusCode);
        var data = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize<JsonElement>(data, Settings.Json);
        return result.ValueKind == JsonValueKind.Object ? result : throw new JsonException();
    }

    async Task<JsonElement> CardAsync(A2aPeer peer, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Min(30, peer.TimeoutSeconds)));
        var path = peer.Url.TrimEnd('/') + "/.well-known/";
        JsonElement card;
        try { card = await RequestAsync(peer, path + "agent-card.json", null, timeout.Token).ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            card = await RequestAsync(peer, path + "agent.json", null, timeout.Token).ConfigureAwait(false);
        }
        var api = Protocol.Array(card, "supportedInterfaces").FirstOrDefault(item =>
            Optional(item, "protocolBinding", 32) == "JSONRPC" && Optional(item, "protocolVersion", 16) is null or "1.0");
        if (api.ValueKind == JsonValueKind.Undefined && card.TryGetProperty("supportedInterfaces", out _))
            throw new InvalidDataException("A2A JSON-RPC is unavailable.");
        var advertised = Optional(api.ValueKind == JsonValueKind.Undefined ? card : api, "url", 2048);
        var destination = peer.RpcUrl ?? peer.Url;
        if (advertised == null || !string.Equals(Address(advertised).AbsoluteUri.TrimEnd('/'),
                Address(destination).AbsoluteUri.TrimEnd('/'), StringComparison.Ordinal) ||
            Optional(api, "tenant", 64) is { Length: > 0 } tenant && tenant != peer.Tenant)
            throw new InvalidDataException("A2A card does not match the operator's endpoint.");
        return card;
    }

    async Task<object> DiscoverAsync(A2aPeer peer, CancellationToken token)
    {
        var card = await CardAsync(peer, token).ConfigureAwait(false);
        return new
        {
            agent = peer.Name, name = Clean(Required(card, "name", 256)),
            description = Clean(Optional(card, "description", 2048) ?? ""),
            skills = Protocol.Array(card, "skills").Take(32).Select(s => new
            {
                name = Clean(Optional(s, "name", 128) ?? ""), description = Clean(Optional(s, "description", 512) ?? "")
            }).ToArray()
        };
    }

    async Task<JsonElement> RpcAsync(A2aPeer peer, string method, object args, CancellationToken token)
    {
        var id = Protocol.Id("rpc");
        var answer = await RequestAsync(peer, peer.RpcUrl ?? peer.Url,
            new { jsonrpc = "2.0", id, method, @params = args }, token).ConfigureAwait(false);
        if (Optional(answer, "jsonrpc", 8) != "2.0" || Optional(answer, "id", 128) != id ||
            answer.TryGetProperty("error", out _)) throw new InvalidDataException();
        var result = Field(answer, "result");
        if (result.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        if (result.TryGetProperty("task", out var task))
        {
            if (result.TryGetProperty("message", out _)) throw new InvalidDataException();
            return task;
        }
        return result.TryGetProperty("message", out var direct) ? direct : result;
    }

    async Task<PeerReply> SendAsync(Outbox history, A2aPeer peer, string text, string? context, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(peer.TimeoutSeconds));
        var id = Protocol.Id("msg");
        var remote = history.Begin(peer, context, id, text, out var local);
        string? pending = null;
        try
        {
            await CardAsync(peer, timeout.Token).ConfigureAwait(false);
            var result = await RpcAsync(peer, "SendMessage", new
            {
                message = Message("ROLE_USER", text, remote, id), tenant = peer.Tenant
            }, timeout.Token).ConfigureAwait(false);
            string? taskId = null;
            int delay = 500;
            while (true)
            {
                if (Optional(result, "contextId", 64) is { } returned && returned != remote)
                    throw new InvalidDataException();
                var status = Field(result, "status");
                var state = Completed;
                if (status.ValueKind == JsonValueKind.Object)
                {
                    var current = Required(result, "id", 128);
                    if (taskId != null && current != taskId) throw new InvalidDataException();
                    taskId = current;
                    state = Required(status, "state", 64);
                }
                else if (taskId != null || Optional(result, "role", 32) is not ("ROLE_AGENT" or "agent"))
                    throw new InvalidDataException();
                if (state is Working or "TASK_STATE_SUBMITTED")
                {
                    if (pending != state) history.Finish(id, remote, "", state);
                    pending = state;
                    await Task.Delay(delay, timeout.Token).ConfigureAwait(false);
                    delay = Math.Min(4000, delay * 2);
                    result = await RpcAsync(peer, "GetTask", new { id = taskId, tenant = peer.Tenant }, timeout.Token)
                        .ConfigureAwait(false);
                    continue;
                }
                if (state is Failed or Canceled or "TASK_STATE_REJECTED")
                {
                    history.Finish(id, remote, "", state);
                    return new(peer.Name, local, state, "The peer did not complete the request.", true);
                }
                if (state is not (Completed or InputRequired)) throw new InvalidDataException();
                var artifact = Protocol.Array(result, "artifacts").FirstOrDefault();
                var source = artifact.ValueKind == JsonValueKind.Object ? artifact :
                    status.ValueKind == JsonValueKind.Object ? Field(status, "message") : result;
                var reply = Clean(Text(source));
                history.Finish(id, remote, reply, state);
                return new(peer.Name, local, state, reply, false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var issue = ex switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "Peer refused authentication.",
                HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "Peer rate limit reached.",
                _ => "No confirmed reply. Check the peer before retrying."
            };
            return new(peer.Name, local, pending ?? "unconfirmed", issue, true);
        }
    }

    async Task<ToolResult> OrchestrateAsync(Outbox history, IReadOnlyList<A2aPeer> peers, string text,
        string mode, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var pool = new SemaphoreSlim(6);
        PeerReply? first = null;
        async Task<PeerReply?> AskAsync(A2aPeer peer)
        {
            try
            {
                await pool.WaitAsync(stop.Token).ConfigureAwait(false);
                try
                {
                    var reply = await SendAsync(history, peer, text, null, stop.Token).ConfigureAwait(false);
                    if (!reply.error && mode == "first" && Interlocked.CompareExchange(ref first, reply, null) == null)
                        await stop.CancelAsync().ConfigureAwait(false);
                    return reply;
                }
                finally { pool.Release(); }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
        }
        var completed = await Task.WhenAll(peers.Select(AskAsync)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var replies = completed.OfType<PeerReply>().OrderBy(r => r.agent, StringComparer.Ordinal).ToArray();
        var best = replies.Where(r => !r.error).MaxBy(r => r.reply.Length);
        if (mode == "first" && first != null) return Output(first);
        if (mode == "best" && best != null) return Output(best);
        return Output(replies, best == null);
    }
}

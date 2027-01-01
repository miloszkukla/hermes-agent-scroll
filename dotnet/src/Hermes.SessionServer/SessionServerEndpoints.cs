using System.Net;
using System.Security.Cryptography;
using Hermes.Application;
using Hermes.Routines;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Hermes.SessionServer;

/// <summary>Local canonical session transport. Register after authenticating the HTTP grant endpoint.</summary>
public static class SessionServerEndpoints
{
    /// <summary>
    /// Map POST /api/gateway/attach and GET /api/ws. The grant handler requires an authenticated
    /// principal or a bearer middleware setting context.Items[typeof(SessionServerEndpoints)] to true.
    /// The socket verifies its own one-use subprotocol grant. Dispose the returned owner before the host.
    /// Groups are disabled unless an operator names two to six member profiles. Shared room text is
    /// routed to each selected member's configured provider and can incur charges.
    /// Optional inbox access accepts only the API scheduler for this profile, outside workspace mode.
    /// Read-only delegation also requires an approved workspace and separate approval for every batch.
    /// Background and review tasks require separate opt-in and an approved local project for file reads.
    /// </summary>
    public static IAsyncDisposable MapSessionServer(WebApplication app, AgentHost host, ApiSessionRegistry registry,
        string? approvedWorkspace = null, IReadOnlyList<string>? groupProfiles = null, RoutineScheduler? apiJobs = null,
        bool allowDelegation = false, bool allowBackground = false)
    {
        var owner = new SessionAuthority(host, registry, approvedWorkspace, groupProfiles, app.Lifetime.ApplicationStopping, apiJobs,
            allowDelegation, allowBackground);
        var tickets = new Tickets();
        app.UseWebSockets();
        app.MapPost("/api/gateway/attach", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!Local(context) || (context.User.Identity?.IsAuthenticated != true &&
                context.Items[typeof(SessionServerEndpoints)] is not true))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var ticket = tickets.Issue();
            if (ticket == null) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            var request = context.Request;
            var endpoint = new
            {
                api_origin = $"{request.Scheme}://{request.Host}",
                runtime_protocol = 1,
                capabilities = new[] { "session-authority-v1" },
                profile_name = host.Profile.Name,
                profile_id = registry.ProfileId,
                instance_id = owner.InstanceId
            };
            return Results.Json(new
            {
                state = "ready",
                endpoint,
                url = $"{(request.IsHttps ? "wss" : "ws")}://{request.Host}/api/ws",
                ticket,
                protocol = Wire.Protocol,
                protocols = new[] { Wire.Protocol, Wire.Prefix + ticket }
            });
        });
        app.MapGet("/api/ws", async (HttpContext context) =>
        {
            if (!Local(context) || !context.WebSockets.IsWebSocketRequest ||
                context.WebSockets.WebSocketRequestedProtocols is not [Wire.Protocol, var grant] ||
                !grant.StartsWith(Wire.Prefix, StringComparison.Ordinal) || !tickets.Consume(grant[Wire.Prefix.Length..]))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync(Wire.Protocol);
            var viewer = new Viewer(owner, socket);
            await viewer.RunAsync(context.RequestAborted, app.Lifetime.ApplicationStopping);
        });
        return owner;
    }

    // Only native clients attach. Never accept a browser Origin, an untrusted Host header,
    // a query token, a reverse-proxy forwarding header or a non-loopback peer.
    static bool Local(HttpContext context)
    {
        var request = context.Request;
        static bool Loopback(IPAddress? ip) => ip != null && IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
        if (!Loopback(context.Connection.RemoteIpAddress) || !Loopback(context.Connection.LocalIpAddress) ||
            request.Headers.ContainsKey("Origin") || request.Headers.ContainsKey("Forwarded") ||
            request.Headers.Keys.Any(h => h.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)) ||
            request.QueryString.HasValue || request.Host.Port.GetValueOrDefault(request.IsHttps ? 443 : 80) != context.Connection.LocalPort)
            return false;
        var host = request.Host.Host;
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(host, out var address) && Loopback(address));
    }

    sealed class Tickets
    {
        readonly Lock _gate = new();
        readonly Dictionary<string, long> _expires = [];

        internal string? Issue()
        {
            lock (_gate)
            {
                var now = Environment.TickCount64;
                foreach (var pair in _expires)
                    if (pair.Value <= now) _expires.Remove(pair.Key);
                if (_expires.Count >= 128) return null;
                var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                _expires.Add(token, now + 30_000);
                return token;
            }
        }

        internal bool Consume(string ticket)
        {
            lock (_gate)
                return _expires.Remove(ticket, out var expiry) && Environment.TickCount64 < expiry;
        }
    }
}

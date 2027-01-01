using System.Net;
using System.Security.Cryptography;
using System.Text;
using Hermes.Application;
using Hermes.SessionServer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Hermes.Server;

/// <summary>Local HTTP and WebSocket host. The caller retains ownership of AgentHost.</summary>
public static class HermesApi
{
    internal const string Model = "hermes-agent";

    internal static byte[] KeyHash(string apiKey, string variable = "API_SERVER_KEY")
    {
        if (string.IsNullOrEmpty(apiKey) || apiKey.Length > 4096 ||
            apiKey.Any(c => c is < '!' or > '~' or ','))
            throw new ArgumentException($"Set {variable} to a non-empty bearer token.", nameof(apiKey));
        return SHA256.HashData(Encoding.UTF8.GetBytes(apiKey));
    }

    public static Task RunAsync(AgentHost host, string apiKey, int port = 8642,
        CancellationToken cancellationToken = default, string? approvedWorkspace = null,
        IReadOnlyList<string>? groupProfiles = null, string? webhookConfig = null, string? a2aConfig = null,
        bool allowDelegation = false, bool allowBackground = false) =>
        RunCoreAsync(host, apiKey, port, cancellationToken, approvedWorkspace, groupProfiles, webhookConfig,
            a2aConfig: a2aConfig, allowDelegation: allowDelegation, allowBackground: allowBackground);

    internal static async Task RunCoreAsync(AgentHost host, string apiKey, int port,
        CancellationToken cancellationToken, string? approvedWorkspace = null,
        IReadOnlyList<string>? groupProfiles = null, string? webhookConfig = null, Action<Uri>? started = null,
        string? a2aConfig = null, WebhookRoutes? preparedWebhooks = null, bool allowDelegation = false,
        bool allowBackground = false)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (allowDelegation && string.IsNullOrWhiteSpace(approvedWorkspace))
            throw new ArgumentException("Choose a workspace before enabling gateway delegation.", nameof(approvedWorkspace));
        if (allowBackground && string.IsNullOrWhiteSpace(approvedWorkspace))
            throw new ArgumentException("Choose a workspace before enabling background tasks.", nameof(approvedWorkspace));
        var keyHash = KeyHash(apiKey);
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var webhooks = webhookConfig == null ? preparedWebhooks : WebhookRoutes.Load(webhookConfig, approvedWorkspace, keyHash);

        // Do not load appsettings, launch URLs or ASPNETCORE_* listen addresses.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(HermesApi).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port, endpoint => endpoint.Protocols = HttpProtocols.Http1);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 36L * 1024 * 1024;
            options.Limits.MaxConcurrentConnections = 64;
            options.Limits.MaxConcurrentUpgradedConnections = 16;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
        });
        builder.Services.AddRouting();
        await using var app = builder.Build();
        await using var peers = a2aConfig == null ? null :
            new A2aRoutes(a2aConfig, approvedWorkspace, apiKey, host, app.Lifetime.ApplicationStopping, webhooks);
        using var registry = new ApiSessionRegistry(host);
        await using var turns = new TurnService(host, registry, app.Lifetime.ApplicationStopping);
        var jobs = new ApiJobs(host, turns);
        app.Use((HttpContext context, RequestDelegate next) => AuthorizeAsync(context, next, keyHash, webhooks, turns, peers));
        Discovery.Map(app, host, turns, jobs, webhooks != null);
        SessionRoutes.Map(app, host, registry, turns);
        TurnRoutes.Map(app, turns, host.Pause.EnsureRunning);
        jobs.Map(app);
        await using var gateway = SessionServerEndpoints.MapSessionServer(app, host, registry, approvedWorkspace, groupProfiles,
            jobs.Scheduler, allowDelegation, allowBackground);
        await app.StartAsync(cancellationToken);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping, cancellationToken);
        var scheduler = jobs.Scheduler.RunAsync(stop.Token);
        try
        {
            started?.Invoke(new Uri(app.Urls.Single()));
            await app.WaitForShutdownAsync(cancellationToken);
        }
        finally
        {
            await stop.CancelAsync();
            try { await scheduler; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private static async Task AuthorizeAsync(HttpContext context, RequestDelegate next, byte[] keyHash,
        WebhookRoutes? webhooks, TurnService turns, A2aRoutes? peers)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        try
        {
            if (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address) ||
                !(request.Host.Host == "127.0.0.1" || request.Host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
                throw new ApiError("Only loopback requests are accepted.", 403, "forbidden");
            if (request.Headers.TryGetValue("Origin", out var origin) &&
                !string.Equals(origin, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase))
                throw new ApiError("Cross-origin requests are disabled.", 403, "forbidden");

            // Dedicated peer credentials can authorize only the exact A2A surface.
            if (peers != null && A2aRoutes.Matches(request.Path))
            {
                await peers.DispatchAsync(context);
                return;
            }

            // Handle signed ingress here and terminate the request. A route
            // secret can never grant access to API or WebSocket endpoints.
            if (webhooks != null && HttpMethods.IsPost(request.Method) &&
                request.Path.StartsWithSegments("/webhooks", StringComparison.Ordinal, out var route))
            {
                await webhooks.DispatchAsync(context, route.Value, turns);
                return;
            }

            bool anonymous = HttpMethods.IsGet(request.Method) &&
                request.Path.Value is "/health" or "/v1/health" or "/api/ws";
            if (!anonymous)
            {
                var values = request.Headers.Authorization;
                if (values.Count != 1 || values[0] is not { } value ||
                    !value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
                    !CryptographicOperations.FixedTimeEquals(keyHash, SHA256.HashData(Encoding.UTF8.GetBytes(value[7..]))))
                {
                    response.Headers.WWWAuthenticate = "Bearer";
                    throw ApiError.Unauthorized();
                }
                context.Items[typeof(SessionServerEndpoints)] = true;
            }
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (response.HasStarted || context.RequestAborted.IsCancellationRequested)
            {
                context.Abort();
                return;
            }
            var error = ApiError.From(ex);
            if (error.Paused) response.Headers["x-should-retry"] = "false";
            response.StatusCode = error.Status;
            await response.WriteAsJsonAsync(error.Body);
        }
    }
}

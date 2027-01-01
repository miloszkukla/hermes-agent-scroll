using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using Hermes.Application;
using Hermes.Core;
using Hermes.Gateway;
using Hermes.Routines;
using Hermes.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Hermes.SessionServer.Tests;

/// <summary>Kestrel on a real ephemeral loopback port and isolated, file-backed profiles.</summary>
internal sealed class LocalApi : IAsyncDisposable
{
    internal const string Token = "test-only-local-api-token";
    internal DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("Hermes-API-");
    internal string Workspace => Path.Combine(Root.FullName, "workspace");
    internal Uri Origin => new(_app!.Urls.Single());
    internal AgentHost Host { get; }
    internal ApiSessionRegistry Registry { get; private set; } = null!;
    internal ScriptedProvider Provider { get; } = new();
    WebApplication? _app;
    IAsyncDisposable? _owner;

    internal LocalApi()
    {
        Directory.CreateDirectory(Workspace);
        Host = new AgentHost(new Profile(Root.FullName, "test"), _ => Provider);
        Host.Configure(new Preferences { Model = "scripted", Instructions = "private-instructions", Vision = true });
    }

    internal async Task StartAsync(bool enableWorkspace = false, IReadOnlyList<string>? groupProfiles = null,
        RoutineScheduler? apiJobs = null, bool allowDelegation = false, string? workspaceOverride = null,
        bool allowBackground = false)
    {
        await StopAsync();
        Registry = new ApiSessionRegistry(Host);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            if (context.Request.Headers.Authorization == "Bearer " + Token)
                context.Items[typeof(SessionServerEndpoints)] = true;
            await next();
        });
        _owner = SessionServerEndpoints.MapSessionServer(_app, Host, Registry,
            workspaceOverride ?? (enableWorkspace ? Workspace : null), groupProfiles, apiJobs, allowDelegation, allowBackground);
        await _app.StartAsync(TestContext.Current.CancellationToken);
    }

    internal async Task<GatewayClient> ConnectAsync()
    {
        var client = new GatewayClient();
        await client.ConnectNativeAsync(Origin, Token, TestContext.Current.CancellationToken);
        return client;
    }

    async Task StopAsync()
    {
        if (_app == null) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _app.StopAsync(limit.Token);
        if (_owner != null) await _owner.DisposeAsync();
        _owner = null;
        await _app.DisposeAsync();
        Registry.Dispose();
        _app = null;
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); }
        finally
        {
            Host.Dispose();
            Root.Delete(true);
        }
    }
}

internal sealed record ModelCall(IReadOnlyList<ChatMessage> Messages, IReadOnlyList<ToolDefinition> Tools,
    Action<string> Delta, CancellationToken Token);

internal sealed class ScriptedProvider : IChatProvider
{
    internal Func<ModelCall, Task<ChatMessage>> Script { get; set; } = call =>
    {
        call.Delta("Hello ");
        call.Delta("world.");
        return Task.FromResult(new ChatMessage("assistant", "Hello world."));
    };
    internal ConcurrentQueue<ModelCall> Calls { get; } = [];

    public Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition> tools,
        Action<string> onText, Action<TokenUsage>? onUsage = null, CancellationToken cancellationToken = default)
    {
        var call = new ModelCall(messages, tools, onText, cancellationToken);
        Calls.Enqueue(call);
        onUsage?.Invoke(new TokenUsage(10, 5));
        return Script(call);
    }
}

internal sealed class Events
{
    readonly Channel<GatewayEvent> _received = Channel.CreateUnbounded<GatewayEvent>();
    internal ConcurrentQueue<GatewayEvent> All { get; } = [];

    internal Events(GatewayClient client)
    {
        client.Received += item =>
        {
            All.Enqueue(item);
            _received.Writer.TryWrite(item);
        };
        client.Disconnected += error => _received.Writer.TryComplete(error);
    }

    internal async Task<GatewayEvent> NextAsync(string type)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            try
            {
                var next = await _received.Reader.ReadAsync(deadline.Token);
                if (next.Type == type) return next;
            }
            catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Expected {type}. Received {string.Join(", ", All.Select(e => e.Type))}.");
            }
        }
    }
}

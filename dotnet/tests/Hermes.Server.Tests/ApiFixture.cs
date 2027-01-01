using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Hermes.Application;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Server.Tests;

internal sealed class FixtureProvider : IChatProvider
{
    internal ConcurrentQueue<IReadOnlyList<ChatMessage>> Calls { get; } = new();
    internal ConcurrentQueue<IReadOnlyList<ToolDefinition>> ToolLists { get; } = new();
    internal TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Func<string, bool>? PauseWhen { get; set; }
    internal Func<string, CancellationToken, Task>? BeforeReply { get; set; }

    public async Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition> tools,
        Action<string> onText, Action<TokenUsage>? onUsage = null, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue(messages.ToArray());
        ToolLists.Enqueue(tools);
        string text = messages[^1].Content;
        if (text == "fail") throw new HttpRequestException("Provider token unsafe-fixture-key");
        onUsage?.Invoke(new TokenUsage(13, 5));
        if (text == "silent") return new ChatMessage("assistant", "no deltas");
        onText("hello ");
        if (BeforeReply != null) await BeforeReply(text, cancellationToken);
        if (text == "hold" || PauseWhen?.Invoke(text) == true)
        {
            Paused.TrySetResult();
            try { await Release.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
        }
        onText(text);
        return new ChatMessage("assistant", "hello " + text, Reasoning: "private reasoning");
    }
}

/// <summary>Real Kestrel on an OS-selected loopback port. No external provider or user profile is used.</summary>
internal sealed class ApiFixture : IAsyncDisposable
{
    internal const string Key = "api-local-fixture-key";
    internal static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("hermes-api-");
    private CancellationTokenSource? _stop;
    private Task? _server;
    internal AgentHost Host { get; }
    internal FixtureProvider Provider { get; } = new();
    internal ConcurrentQueue<string> Models { get; } = new();
    internal HttpClient Client { get; private set; } = null!;

    internal ApiFixture()
    {
        Host = new AgentHost(new Profile(_root.FullName, "api"), options =>
        {
            Models.Enqueue(options.Model);
            return Provider;
        });
        Host.Configure(new Preferences { Model = "fixture", Access = AccessMode.Ask, Instructions = "profile-private" });
        File.WriteAllText(Path.Combine(Host.Profile.Home, "SOUL.md"), "profile-soul-private");
    }

    internal async Task StartAsync(string? webhookConfig = null, string? approvedWorkspace = null, string? a2aConfig = null,
        bool allowDelegation = false, bool allowBackground = false)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        _server = HermesApi.RunCoreAsync(Host, Key, 0, _stop.Token, approvedWorkspace, webhookConfig: webhookConfig,
            started: uri => ready.TrySetResult(uri), a2aConfig: a2aConfig, allowDelegation: allowDelegation,
            allowBackground: allowBackground);
        if (await Task.WhenAny(_server, ready.Task).WaitAsync(TimeSpan.FromSeconds(30), Token) == _server)
            await _server;
        Client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = await ready.Task.WaitAsync(Token),
            Timeout = TimeSpan.FromSeconds(30)
        };
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
    }

    internal async Task StopAsync()
    {
        Client?.Dispose();
        if (_stop == null) return;
        await _stop.CancelAsync();
        if (_server != null) await _server.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        _stop.Dispose();
        _stop = null;
    }

    internal async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body = null,
        HttpStatusCode expected = HttpStatusCode.OK, string? retry = null, string? session = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = JsonContent.Create(body);
        if (retry != null) request.Headers.Add("Idempotency-Key", retry);
        if (session != null) request.Headers.Add("X-Hermes-Session-Id", session);
        using var response = await Client.SendAsync(request, Token);
        Assert.Equal(expected, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    internal async Task<string> NewSessionAsync(string title = "Fixture")
    {
        var created = await SendAsync(HttpMethod.Post, "/api/sessions", new { title }, HttpStatusCode.Created);
        return created.GetProperty("session").GetProperty("id").GetString()!;
    }

    internal static object Chat(string value, bool stream = false) => new
    {
        model = "hermes-agent", messages = new[] { new { role = "user", content = value } }, stream
    };

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); }
        finally
        {
            Host.Dispose();
            _root.Delete(true);
        }
    }
}

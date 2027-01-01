using Hermes.Core;

namespace Hermes.Application;

/// <summary>One ephemeral Codex thread. Only the current text goes to the app-server.</summary>
public interface ICodexChat : IAsyncDisposable
{
    string SessionId { get; }
    string Model { get; }
    Task Completion { get; }
    bool IsRunning { get; }
    Task<ChatMessage> SendAsync(string text, TurnCallbacks? callbacks = null, CancellationToken token = default);
}

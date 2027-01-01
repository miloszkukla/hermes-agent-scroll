using System.Text;
using Hermes.Codex;
using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private sealed class CodexChat(AgentHost host, ICodexLink link, FileStream claim, CheckedCodexWire wire,
        CodexIdentity account, CodexThread thread, LiveBoundary initial) : ICodexChat
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly SemaphoreSlim _turn = new(1, 1);
        private readonly TaskCompletionSource _quit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _stop = new();
        private LiveBoundary _expected = initial;
        private CodexReceipt? _receipt;

        public string SessionId { get; } = initial.SessionId;
        public string Model { get; } = initial.Model!;
        public Task Completion { get; private set; } = Task.CompletedTask;
        public bool IsRunning => !_quit.Task.IsCompleted && !link.Completion.IsCompleted && !host._codexLifetime.IsCancellationRequested;

        internal void Observe()
        {
            wire.Check = CheckRequest;
            Completion = ObserveAsync();
        }

        private void CheckRequest(string method, CancellationToken token)
        {
            Verify();
            if (method != "turn/start") return;
            if (_receipt != null) throw ChangedCodex();
            host.Pause.EnsureRunning();
            _receipt = host.Store.BeginCodexRequest(_expected, token);
            host.Pause.EnsureRunning();
            Verify();
        }

        private void Verify()
        {
            if (!IsRunning || !host.ChatInUse(SessionId) || host.Store.ReadLiveBoundary(SessionId) != _expected)
                throw ChangedCodex();
            link.Check();
        }

        private async Task ConfirmAccountAsync(CancellationToken token)
        {
            Verify();
            if (await CodexAccount.ReadAsync(wire, token).ConfigureAwait(false) != account) throw ChangedCodex();
            token.ThrowIfCancellationRequested();
            Verify();
        }

        public async Task<ChatMessage> SendAsync(string text, TurnCallbacks? callbacks = null, CancellationToken token = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
            if (text.Length > 128 * 1024 || Utf8.GetByteCount(text) > 128 * 1024 ||
                WorkspaceReferences.HasHiddenControls(text) || LiveReplyShare.ContainsInvitation(text) ||
                AttachedContext.IsExpanded(text) || host.RedactCredentials(text) != text)
                throw new ArgumentException("Enter plain text up to 128 KiB without credentials, attached context or control characters.");
            callbacks ??= new();
            if (callbacks.WorkspaceInput != null || callbacks.Steering != null || callbacks.OfferFallbacks ||
                callbacks.Ask != null || callbacks.Approve != null || callbacks.Browser != null ||
                callbacks.Personality != null || callbacks.MessagingStyle || callbacks.RecalledInput != null ||
                callbacks.ReviewSnapshot != null || callbacks.AllowDelegation || callbacks.WorkerScope != null ||
                callbacks.WorkerChanged != null || callbacks.Reply != null || callbacks.LiveReply != null ||
                callbacks.Fast != null || callbacks.Reasoning != null || callbacks.Desktop != null)
                throw new InvalidOperationException("The Codex chat accepts direct text without tools or other conversation modes.");
            host.CheckCodexAccess(CodexOperation.Chat, token);
            if (!await _turn.WaitAsync(0, token).ConfigureAwait(false))
                throw new InvalidOperationException("The Codex chat is already answering.");
            bool success = false;
            try
            {
                if (!IsRunning) throw ChangedCodex();
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
                lifetime.CancelAfter(TimeSpan.FromMinutes(10));
                var ct = lifetime.Token;
                await ConfirmAccountAsync(ct).ConfigureAwait(false);
                host.Pause.EnsureRunning();
                var user = host.Store.AppendBatch(SessionId, [new ChatMessage("user", text)], null, null,
                    _expected.LastSequence == 0 ? TitleFrom(text) : null, expectedLive: _expected)[0];
                _expected = _expected with { LastSequence = user.Sequence };
                callbacks.Committed?.Invoke(user);

                // Codex owns this thread. Never send local history, a draft or an interrupted turn again.
                var answer = await thread.SendAsync(text, _ => { }, ct).ConfigureAwait(false);
                // Charge a confirmed, correlated turn even when the answer cannot be published.
                if (_receipt == null || answer.Usage != null && !host.Store.SettleCodexRequest(_receipt, answer.Usage))
                    throw ChangedCodex();
                await ConfirmAccountAsync(ct).ConfigureAwait(false);
                if (host.RedactCredentials(answer.Text) != answer.Text || LiveReplyShare.ContainsInvitation(answer.Text))
                    throw new InvalidOperationException("The Codex answer contained sensitive information and was withheld.");
                var reply = host.Store.AppendBatch(SessionId, [new ChatMessage("assistant", answer.Text)], null, null,
                    expectedLive: _expected)[0];
                _expected = _expected with { LastSequence = reply.Sequence };
                callbacks.Delta?.Invoke(reply.Content);
                if (answer.Usage != null) callbacks.Usage?.Invoke(answer.Usage);
                callbacks.Committed?.Invoke(reply);
                success = true;
                return reply;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && IsRunning)
            {
                throw new InvalidOperationException("Codex did not finish in time. Check the saved conversation before starting a new one.");
            }
            finally
            {
                _receipt = null;
                if (!success) _quit.TrySetResult();
                _turn.Release();
                if (!success) await Completion.ConfigureAwait(false);
            }
        }

        public ValueTask DisposeAsync()
        {
            _quit.TrySetResult();
            return new ValueTask(Completion);
        }

        private async Task ObserveAsync()
        {
            await Task.WhenAny(_quit.Task, link.Completion).ConfigureAwait(false);
            _quit.TrySetResult();
            try
            {
                await _stop.CancelAsync().ConfigureAwait(false);
                // Give an admitted turn time to send its one bounded interrupt before tearing down the pipes.
                if (await _turn.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false)) _turn.Release();
            }
            finally
            {
                try { await link.DisposeAsync().ConfigureAwait(false); }
                finally
                {
                    _stop.Dispose();
                    claim.Dispose();
                    lock (host._settingsLock)
                        if (host._codexChat == this) host._codexChat = null;
                }
            }
        }
    }
}

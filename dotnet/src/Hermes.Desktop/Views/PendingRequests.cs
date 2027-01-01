using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    // One callback scope per physical send. A queue can reuse the same chat and Turn
    // cancellation source across several sends. The physical token cannot cross that seam.
    private sealed record RequestOwner(AgentHost Host, ChatViewModel Chat, string Id,
        CancellationTokenSource? Turn = null, CancellationToken Physical = default,
        GatewayClient? Gateway = null, GatewayPrompt? Prompt = null, bool ForegroundOnly = false)
    {
        public bool RequireReview { get; set; }
    }

    private sealed class PendingRequest(RequestOwner owner, string kind, CancellationTokenSource stop)
    {
        public RequestOwner Owner { get; } = owner;
        public string Kind { get; } = kind;
        public CancellationTokenSource Stop { get; } = stop;
        public TaskCompletionSource? Review { get; set; }
        public CancellationTokenSource? Presenting { get; set; }
        public bool Parked => Review is { Task.IsCompleted: false } && !Stop.IsCancellationRequested;
    }

    private readonly List<PendingRequest> _pendingRequests = [];

    private bool RequestCurrent(RequestOwner owner)
    {
        var chat = owner.Chat;
        if (_closing || _host != owner.Host || _gateway != owner.Gateway || chat.Removed || chat.Archived ||
            chat.Id != owner.Id || _open.GetValueOrDefault(owner.Id) != chat) return false;
        if (owner.Gateway is { } client)
            return chat.Remote && owner.Prompt is { } prompt && prompt.SessionId == owner.Id && client.IsPromptCurrent(prompt);
        return !chat.Remote && chat.Busy && !owner.Physical.IsCancellationRequested &&
            owner.Turn is { IsCancellationRequested: false } && chat.Turn == owner.Turn;
    }

    private void RetireRequests(bool all = false, ChatViewModel? ended = null)
    {
        foreach (var request in _pendingRequests.ToArray())
            if (all || request.Owner.Chat == ended || !RequestCurrent(request.Owner))
                request.Stop.Cancel();
    }

    private void LeaveReview(ChatViewModel chat)
    {
        foreach (var request in _pendingRequests.ToArray())
            if (request.Owner.Chat == chat) request.Presenting?.Cancel();
    }

    private Task<T> RequestAsync<T>(RequestOwner? owner, string kind, bool strict, Func<CancellationToken, Task<T>> show,
        CancellationToken token, T refused)
    {
        if (owner == null) return OnDispatcherAsync(() => show(token), token);
        if (Dispatcher.UIThread.CheckAccess()) return DecideAsync(owner, kind, strict, show, token, refused);
        return Dispatcher.UIThread.InvokeAsync(() => DecideAsync(owner, kind, strict, show, token, refused));
    }

    private async Task<T> DecideAsync<T>(RequestOwner owner, string kind, bool strict, Func<CancellationToken, Task<T>> show,
        CancellationToken token, T refused)
    {
        token.ThrowIfCancellationRequested();
        if (!RequestCurrent(owner)) throw new OperationCanceledException();
        var chat = owner.Chat;
        strict |= owner.ForegroundOnly || chat.HasBrowser;
        if (strict && (chat != _current || _settingsOpen || _checkingClose)) return refused;
        RetireRequests();
        var count = _pendingRequests.Count(item => item.Owner.Chat == chat && !item.Stop.IsCancellationRequested);
        if (count >= 8 || _pendingRequests.Count(item => !item.Stop.IsCancellationRequested) >= 64) return refused;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, token, owner.Physical);
        var request = new PendingRequest(owner, kind, stop);
        _pendingRequests.Add(request);
        bool park = chat != _current || count > 0 || owner.RequireReview;
        owner.RequireReview = false;
        try
        {
            while (true)
            {
                if (park)
                {
                    if (strict) return refused;
                    request.Review = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    RenderTabs();
                    await request.Review.Task.WaitAsync(stop.Token);
                    request.Review = null;
                    RenderTabs();
                }

                // Only a foreground review may own the dialog slot. Recheck after
                // waiting for an earlier dialog, and again after the modal closes.
                await _questions.WaitAsync(stop.Token);
                try
                {
                    if (!RequestCurrent(owner) || stop.IsCancellationRequested) throw new OperationCanceledException();
                    if (chat != _current || _settingsOpen || _checkingClose)
                    {
                        park = true;
                        continue;
                    }
                    using var visible = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    request.Presenting = visible;
                    var result = await show(visible.Token);
                    if (!RequestCurrent(owner) || stop.IsCancellationRequested) throw new OperationCanceledException();
                    if (!visible.IsCancellationRequested && chat == _current && !_settingsOpen && !_checkingClose)
                        return result;
                    park = true;
                }
                finally
                {
                    request.Presenting = null;
                    _questions.Release();
                }
            }
        }
        finally
        {
            _pendingRequests.Remove(request);
            if (!_closing && request.Review != null) RenderTabs();
        }
    }

    private Button ReviewBadge(PendingRequest request, int? count = null)
    {
        var review = request.Review;
        var label = count.HasValue ? $"Needs input · {count}" : "Review";
        var button = Ui.Button(label, (_, _) => Run(() => ReviewRequestAsync(request, review)), "compact");
        button.Classes.Add(count.HasValue ? "primary" : "selected");
        var description = $"Review {request.Kind} for {request.Owner.Chat.Title}";
        AutomationProperties.SetName(button, count.HasValue ? $"{label}. {description}" : description);
        ToolTip.SetTip(button, description);
        return button;
    }

    private async Task ReviewRequestAsync(PendingRequest request, TaskCompletionSource? review)
    {
        RetireRequests();
        var owner = request.Owner;
        bool CanReview() => review != null && request.Review == review && request.Parked &&
            _pendingRequests.Contains(request) && RequestCurrent(owner) && !_checkingClose && !_settingsOpen &&
            _questions.CurrentCount != 0 && !OwnedWindows.Any(window => window.IsVisible);
        if (!CanReview()) return;
        if (owner.Chat != _current)
        {
            var previous = _current;
            var navigation = ++_openRequest;
            await SaveDraftAsync(previous);
            if (!CanReview() || _current != previous || _openRequest != navigation) return;
            // Do not remount the owner's gateway subscription to switch tabs.
            Select(owner.Chat);
            Remember(owner.Id);
        }
        if (_current == owner.Chat && CanReview()) review!.TrySetResult();
    }
}

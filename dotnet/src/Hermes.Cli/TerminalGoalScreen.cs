using System.Text;
using Hermes.Core;

namespace Hermes.Cli;

internal sealed class TerminalGoalScreen(TextWriter terminal, TerminalPaste keys, ITerminalReviewFixture? fixture,
    CancellationToken lifetime, Func<bool> current, string profile, Func<string, string> redact) :
    TerminalReviewScreen(terminal, keys, fixture, lifetime, "Completion contract", "GOAL",
        "Enlarge the terminal to at least 72 columns and 14 rows before reviewing a goal.")
{
    private void CheckReview(string text)
    {
        Check();
        if (!current() || !Visible(text, lines: true) || redact(text) != text)
            throw new InvalidOperationException();
    }

    internal async Task<bool> ReviewAsync(string title, string details, CancellationToken token)
    {
        if (title.Length is < 1 or > 160 || !Visible(title) ||
            !details.StartsWith($"Profile   {profile}\n", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(details[(details.IndexOf('\n') + 1)..]) ||
            Encoding.UTF8.GetByteCount(details) > 32 * 1024 || details.Count(c => c == '\n') >= 256)
            throw new InvalidOperationException();
        string text = $"{title}\n\n{details}";
        CheckReview(text);
        bool accepted = await ConfirmAsync(text, token);
        token.ThrowIfCancellationRequested();
        CheckReview(text);
        return accepted;
    }

    // Only the running agent may issue ordinary tool requests, and only after its run review.
    internal async Task<T?> ReviewedAsync<T>(string expected, Func<ApprovalHandler, Task<T?>> operation,
        ApprovalHandler? tools = null) where T : class
    {
        using var lifetime = new CancellationTokenSource();
        var gate = new Lock();
        TaskCompletionSource? restoring = null;
        bool closed = false, completed = false, declined = false;
        async Task<bool> Approve(ApprovalRequest request, CancellationToken owner)
        {
            owner.ThrowIfCancellationRequested();
            TaskCompletionSource? review = null;
            lock (gate)
            {
                if (closed || declined || restoring != null) throw new InvalidOperationException();
                if (completed)
                {
                    if (tools == null || request.ToolName is "goal_draft_send" or "goal_contract_save" or "goal_contract_run")
                        throw new InvalidOperationException();
                }
                else
                {
                    if (request.ToolName != expected) throw new InvalidOperationException();
                    review = restoring = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
            if (review == null) return await tools!(request, owner);
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, owner);
                bool accepted = await ReviewAsync(request.Description, request.Details, linked.Token);
                lock (gate)
                {
                    if (closed) throw new InvalidOperationException();
                    if (!accepted) declined = true;
                    else if (expected == "goal_draft_send")
                    {
                        expected = "goal_contract_save";
                        Terminal.WriteLine("Drafting a completion contract… Ctrl+C cancels.");
                        Terminal.Flush();
                    }
                    else completed = true;
                }
                return accepted;
            }
            finally
            {
                lock (gate) restoring = null;
                review.TrySetResult();
            }
        }

        try
        {
            T? result = await operation(Approve);
            lock (gate)
                if (result != null && (!completed || restoring != null)) throw new InvalidOperationException();
            return result;
        }
        finally
        {
            // A cancellation can release the host before its approval screen has drained the keyboard.
            Task? pending;
            lock (gate)
            {
                closed = true;
                pending = restoring?.Task;
            }
            if (pending != null)
            {
                try { await lifetime.CancelAsync(); }
                finally { await pending; }
            }
        }
    }
}

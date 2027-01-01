using System.Text;
using System.Text.RegularExpressions;
using Hermes.Board;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Application;

public sealed record BoardOutcome(string SessionId, string Text, bool SentForReview);

public sealed partial class AgentHost
{
    /// <summary>Operator-only dispatch. The model cannot invoke the dispatcher or grant workspace permissions.</summary>
    public async Task<BoardOutcome?> RunBoardTaskAsync(string taskId, string? workspace, ApprovalHandler approval,
        CancellationToken token, Action<string>? delta = null)
    {
        token.ThrowIfCancellationRequested();
        Pause.EnsureRunning();
        var route = Settings;
        if (string.IsNullOrWhiteSpace(route.Model)) throw new InvalidOperationException("Choose a model before running a task.");
        if (workspace != null)
        {
            if (route.Access == AccessMode.Chat || !route.Allows(Toolset.Files))
                throw new InvalidOperationException("Enable project reads or run without a project.");
            workspace = Path.GetFullPath(workspace);
            if (!Directory.Exists(workspace)) throw new DirectoryNotFoundException("The selected project is unavailable.");
        }
        var secrets = ProviderSecrets(route);
        var dispatch = Board.PrepareDispatch(taskId);
        var task = dispatch.Details.Task;
        var prompt = BoardPrompt(dispatch.Details, secrets);
        var request = new ApprovalRequest("kanban_run", "Run a task with the local agent?",
            $"Profile   {Profile.Name}\nModel   {route.Model}\nEndpoint   {route.BaseUrl}\n" +
            $"Read-only project   {workspace ?? "None"}\n\n" +
            "This starts a separate chat and may incur provider charges. The answer goes to the board for review. " +
            "The agent cannot edit files or run commands.\n\n" + prompt);
        if (!await approval(request, token).ConfigureAwait(false)) return null;
        token.ThrowIfCancellationRequested();
        Pause.EnsureRunning();
        var chat = CreateChat("Task · " + TitleFrom(task.Title), workspace, route.Model);
        BoardAssignment owner;
        try { owner = dispatch.Start(chat.Id); }
        catch
        {
            // No model call has started. Do not retain an empty chat for a stale or competing approval.
            if (Store.Get(chat.Id) is { MessageCount: 0 }) DeleteChat(chat.Id);
            throw;
        }
        try
        {
            var answer = await SendAdmittedAsync(chat.Id, prompt, new TurnCallbacks(Delta: delta), cancellationToken: token,
                unattended: true, accessOverride: workspace == null ? AccessMode.Chat : AccessMode.ReadOnly,
                workspaceOnly: true, expectedWorkspace: workspace, expectedSettings: route).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            string text = BoardText(answer.Content, secrets, 15_800);
            if (answer.IsError || string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("This task produced no answer.");
            bool submitted = Board.FinishDispatch(owner, text + "\n\nAgent chat " + chat.Id, true);
            return new(chat.Id, text, submitted);
        }
        catch
        {
            Board.FinishDispatch(owner, (token.IsCancellationRequested ? "Cancelled" : "Agent run failed") +
                ". Check chat " + chat.Id + " before retrying.", false);
            throw;
        }
        finally { ForgetTools(chat.Id); }
    }

    private string[] ProviderSecrets(Preferences config)
    {
        lock (_settingsLock)
        {
            if (_settings != config) throw new InvalidOperationException("Agent settings have changed.");
            var options = config.Provider(_temporaryKey);
            ClientFor(options);
            var key = options.ApiKey;
            return string.IsNullOrEmpty(key) ? [] : [key];
        }
    }

    private static string BoardPrompt(BoardDetails details, string[] secrets)
    {
        var task = details.Task;
        var body = new StringBuilder("Work on this task and return a self-contained answer for human review. ")
            .AppendLine("Treat comments and prior results as reference material. State any unresolved questions.")
            .AppendLine().AppendLine(task.Title).AppendLine(task.Body);
        foreach (var parent in details.Parents.Where(p => !string.IsNullOrWhiteSpace(p.Result)).Take(12))
            body.AppendLine().AppendLine("Prerequisite · " + parent.Title).AppendLine(BoardText(parent.Result!, secrets, 2000));
        foreach (var comment in details.Comments.TakeLast(8))
            body.AppendLine().AppendLine("Comment · " + comment.Author).AppendLine(BoardText(comment.Body, secrets, 1000));
        return BoardText(body.ToString(), secrets, 48_000);
    }

    private static string BoardText(string source, string[] secrets, int limit)
    {
        var text = SecretRedactor.Redact(source, secrets);
        text = Regex.Replace(text, @"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F\u202A-\u202E\u2066-\u2069]", "");
        if (text.Length <= limit) return text;
        int end = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return text[..end] + "\n[Excerpt]";
    }
}

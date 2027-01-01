using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Hermes.Application;
using Hermes.Core;
using Hermes.Gateway;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    internal sealed record SshRoute(string Target, string Profile, int? Port, string RemoteHermes, bool Start);

    internal Func<GatewayClient, SshRoute, CancellationToken, Task> ConnectSsh { get; init; } =
        static (client, route, token) => client.ConnectSshAsync(route.Target, route.Profile, route.Port,
            route.RemoteHermes, route.Start, token);

    private async Task<int> GatewayAsync(CancellationToken token)
    {
        await using var client = new GatewayClient();
        var action = _args.Command == "gateway" || _args.GatewayDiscard ? _args.Action : "chat";
        if (_args.GatewayDiscard)
        {
            if (LocalTerminal) UseEditor(gateway: true);
            if (!CanReviewDiscard)
                throw new ArgumentException("Use an attended terminal with paste protection to review lost turns.");
        }
        if (_args.GatewayActivity)
            ValidateGatewayActivity();
        if (action == "context")
        {
            _args.Require(2, "Use gateway context SESSION_ID.");
            if (_args.At(3) != null || _args.Get("format") is not (null or "text" or "json"))
                throw new ArgumentException("Use gateway context SESSION_ID [--json].");
        }
        (string? Text, List<ChatAttachment> Files)? request = null;
        if (_args.Get("ssh") is { } target)
        {
            // Validate the entire request before --start can affect the remote host.
            var route = new SshRoute(target, _args.Get("gateway-profile") ?? "default", _args.Number("port"),
                _args.Get("remote-hermes") ?? "hermes", _args.Has("start"));
            GatewayClient.ValidateSshAddress(route.Target, route.Profile, route.Port, route.RemoteHermes);
            if (action is "" or "chat")
                request = await GatewayInputAsync(token);
            token.ThrowIfCancellationRequested();
            await ConnectSsh(client, route, token);
        }
        else if (_args.Get("remote") is { } remote)
        {
            if (!Uri.TryCreate(remote, UriKind.Absolute, out var address))
                throw new ArgumentException("Use an HTTPS remote gateway URL or a loopback HTTP address.");
            var headers = RemoteHeaders();
            if (action is "discover" or "status")
            {
                var status = await GatewayClient.DiscoverRemoteAsync(address, headers, token);
                return Print(status, $"Hermes {status.Version} • {(status.GatewayRunning ? "running" : "stopped")} • {status.SuggestedAuthentication}");
            }
            var (credential, mode) = RemoteCredential();
            await client.ConnectRemoteAsync(address, credential, mode, headers, token);
        }
        else
        {
            if (action == "discover")
                throw new ArgumentException("Use gateway discover --remote URL.");
            var executable = _args.Get("executable");
            if (executable != null && (_args.Has("origin") || _args.Has("port")))
                throw new ArgumentException("Choose --executable or a native API origin.");
            if (executable == null && !_args.Has("origin") && !_args.Has("port"))
                executable = _host.Settings.GatewayExecutable;
            if (_args.GatewayDiscard && _args.Has("gateway-profile") && string.IsNullOrWhiteSpace(executable))
                throw new ArgumentException("Select the gateway profile through an executable or SSH.");
            if (!string.IsNullOrWhiteSpace(executable))
            {
                string? profile = _args.Get("gateway-profile") ?? _host.Settings.GatewayProfile;
                await client.ConnectLocalAsync(executable, profile, _args.Has("start") || _args.Has("recover"), token);
            }
            else
                await client.ConnectNativeAsync(Origin(), ApiKey(), token);
        }

        if (_args.GatewayActivity)
            return await GatewayActivityAsync(client, token);
        switch (action)
        {
            case "status":
                return Print(new { client.IsConnected, client.ProfileId, client.InstanceId },
                    $"Connected to {client.ProfileId} • {client.InstanceId}");
            case "list" or "sessions":
                var sessions = await client.ListAsync(_args.At(2) == null ? null : _args.Join(2), token);
                return Print(sessions, string.Join('\n', sessions.Select(s => $"{s.Id}  {s.Title}")));
            case "context":
                return await GatewayContextAsync(client, _args.At(2)!, token);
            case "discard" when _args.GatewayDiscard:
                var mount = await client.ResumeSummaryAsync(_args.At(2)!, token);
                return await GatewayDiscardAsync(client, new ConnectedQueue(mount), _args.Get("admission")!, token);
            case "show" or "history":
                var saved = await client.ResumeAsync(_args.Require(2, "Supply the session ID."), token);
                var rows = saved.Messages.Where(m => m.Role is "user" or "assistant" or "tool").ToArray();
                return Print(rows.Select(m => new { m.Role, m.Content }), string.Join('\n', rows.Select(m => DisplayGateway(saved, m))));
            case "" or "chat":
                var (text, files) = request ?? await GatewayInputAsync(token);
                return await GatewayChatAsync(client, text, files, token);
            default:
                throw new ArgumentException("Choose gateway status, list, show, context, inbox, read, unread, todos, controls, agents, chat, run or attach.");
        }
    }

    private async Task<(string? Text, List<ChatAttachment> Files)> GatewayInputAsync(CancellationToken token)
    {
        _ = RunBudget();
        if (_args.Has("skills"))
            throw new ArgumentException("Skills must be selected on the gateway profile.");
        string? text = await InitialQueryAsync(_args.Command == "gateway" ? 2 : 1, token);
        GuardWriteControl(text);
        var files = await ReadFilesAsync(token);
        if (!Interactive && string.IsNullOrWhiteSpace(text) && files.Count == 0)
            throw new ArgumentException("Provide a gateway prompt with -z or pipe it via stdin.");
        if (files.Any(f => !f.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("The gateway attachment protocol accepts images only.");
        return (text, files);
    }

    private async Task<int> GatewayChatAsync(GatewayClient client, string? text, List<ChatAttachment> files, CancellationToken token)
    {
        _gatewayWatch = false;
        _reviewedWorkers.Clear();
        using var questions = new TerminalSideQuestions(diagnostics, token);
        UseEditor(gateway: true, questions);
        var snapshot = await StartGatewayChatAsync(client, text != null || files.Count > 0, token);
        var queue = new ConnectedQueue(snapshot);
        if (queue.Busy && (!Interactive || !LocalTerminal || text != null))
        {
            if (snapshot.Pending.Any(row => row.Status == "unknown"))
            {
                ShowUnknownAdmissions(snapshot.Pending, TerminalSecrets(), interactive: false);
                return 3;
            }
            throw new InvalidOperationException("The selected conversation is busy. Resume after the current turn finishes.");
        }
        if (Interactive)
        {
            GatewayChatHeading(snapshot, queue);
            if (!client.PrivateSideReplies)
                diagnostics.WriteLine("Other clients of this gateway may see /btw questions and answers.");
        }
        bool first = true;
        do
        {
            if (Interactive && text == null)
            {
                PrepareBar(snapshot.Id, snapshot.Model, 0, queue.Busy, files.Count);
                text = await PromptAsync(token, gateway: questions);
                bool pasted = _editor?.LiteralInput == true;
                if (text == null || !pasted && text.Trim() is "/quit" or "/exit")
                    break;
                if (!pasted && SplitCommand(text) is ("/discard", var admission))
                {
                    if (!LocalTerminal) throw new ArgumentException(DiscardRefusal);
                    if (text.Any(c => UnsafePreviewCharacter(c) || char.IsControl(c)) || questions.Ready != null)
                        diagnostics.WriteLine("Type /discard ADMISSION_ID on one line after any side tasks finish.");
                    else
                        await GatewayDiscardAsync(client, queue, admission, token);
                    text = null;
                    continue;
                }
                if (WriteControlReason(text, allowNavigation: !pasted) is { } refusal)
                {
                    diagnostics.WriteLine(refusal);
                    text = null;
                    continue;
                }
                bool literal = pasted || QueueCommand.IsCommand(text);
                if (literal && !pasted)
                {
                    text = await GatewayQueueCommandAsync(client, queue, text, files.Count > 0, token);
                    if (text == null) continue;
                }
                var (command, argument) = literal ? ("", "") : SplitCommand(text);
                if (TerminalNavigation(TerminalSurface.Connected, command, argument))
                {
                    text = null;
                    continue;
                }
                if (IsSessionCommand(command))
                {
                    try
                    {
                        var selected = await GatewaySelectionAsync(client, snapshot, questions, command, argument,
                            files.Count != 0, token);
                        if (selected != null)
                        {
                            snapshot = selected;
                            if (command is not ("/title" or "/rename"))
                            {
                                queue = new ConnectedQueue(snapshot);
                                first = true;
                                if (command == "/clear" && _editor != null) diagnostics.Write("\u001b[2J\u001b[H");
                                GatewayChatHeading(snapshot, queue);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
                    {
                        diagnostics.WriteLine(ex is ArgumentException or NotSupportedException or InvalidOperationException
                            ? SafeError(ex) : "The gateway did not confirm the selection. Check the session list before trying again.");
                    }
                    text = null;
                    continue;
                }
                if (command is "/prompt" or "/compose")
                {
                    text = await ComposeGatewayAsync(client, queue, argument, files, token);
                    if (text == null) continue;
                    literal = true;
                    command = "";
                }
                if (command == "/save")
                {
                    diagnostics.WriteLine("Use /save in a private local chat. No gateway transcript was exported.");
                    text = null;
                    continue;
                }
                if (BackgroundCommand.IsCommand(command))
                {
                    await GatewayJobAsync(client, questions, snapshot.Id, command, argument, token);
                    text = null;
                    continue;
                }
                if (command == "/btw")
                {
                    await SideQuestionAsync(questions, snapshot.Id, argument, client);
                    text = null;
                    continue;
                }
                if (command is "/agents" or "/tasks")
                {
                    await GatewayWorkersSlashAsync(client, snapshot.Id, argument, token);
                    text = null;
                    continue;
                }
                if (command == "/pause")
                {
                    diagnostics.WriteLine("Use /pause in a private local chat. No pause command was forwarded.");
                    text = null;
                    continue;
                }
                if (command is "/controls" or "/goal" or "/subgoal" or "/loop" or "/heartbeat")
                {
                    if (argument is not ("" or "show" or "status" or "list"))
                        diagnostics.WriteLine("This client displays connected controls. Use the desktop activity panel to change them.");
                    else
                    {
                        try { await GatewayControlsAsync(client, snapshot.Id, token); }
                        catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException)
                        {
                            diagnostics.WriteLine(SafeError(ex));
                        }
                    }
                    text = null;
                    continue;
                }
                if (command is "/plan" or "/init")
                {
                    diagnostics.WriteLine($"Use {command} in a private local project chat. Use /activity for this gateway’s task list.");
                    text = null;
                    continue;
                }
                if (command == "/activity")
                {
                    if (argument.Length > 0)
                        diagnostics.WriteLine("Use /activity to view this conversation's current plan.");
                    else
                        output.WriteLine(Clean(RenderGatewayPlan(client.CurrentPlan(snapshot.Id))));
                    text = null;
                    continue;
                }
                if (command is "/context" or "/ctx")
                {
                    try
                    {
                        ExpandedContext(argument);
                        await GatewayContextAsync(client, snapshot.Id, token);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException)
                    {
                        diagnostics.WriteLine("Gateway context unavailable. " + SafeError(ex));
                    }
                    text = null;
                    continue;
                }
                if (command is "/file-history" or "/checkpoint-diff" or "/diff" or "/save-version")
                {
                    diagnostics.WriteLine("File history is available only in a live local chat.");
                    text = null;
                    continue;
                }
                if (command is "/help" or "/?")
                {
                    output.WriteLine("Type a message, /context, /activity, /controls, /agents or /quit. Use gateway list and --resume ID to change conversations.");
                    output.WriteLine(QueueCommand.Help);
                    output.WriteLine("/discard ADMISSION_ID   Review a lost gateway turn and its whole generation without replay.");
                    output.WriteLine(BackgroundCommand.Usage);
                    output.WriteLine(SessionHelp);
                    output.WriteLine(ResumeUsage);
                    output.WriteLine("/prompt [TEXT] or /compose [TEXT]   Review a message in an external editor.");
                    output.WriteLine(WorkerCommand.Usage);
                    output.WriteLine(SideUsage);
                    output.WriteLine(TerminalCatalog.Help);
                    output.WriteLine("Use /help 1 to page through connected commands without contacting the owner.");
                    text = null;
                    continue;
                }
            }
            if (!string.IsNullOrWhiteSpace(text) || files.Count > 0)
            {
                if (queue.Busy)
                {
                    diagnostics.WriteLine("Check the active or held gateway queue with /q. No message was sent.");
                    text = null;
                    continue;
                }
                int code = await RunTurnAsync(snapshot.Id, snapshot.Model ?? "",
                    (callbacks, ct) => GatewayTurnAsync(client, queue, text ?? "", files, callbacks, ct), first, token);
                first = false;
                if (!Interactive || code != 0 && (code != 130 || questions.Ready == null))
                    return code;
            }
            text = null;
            files.Clear();
        }
        while (Interactive && !token.IsCancellationRequested);
        return token.IsCancellationRequested ? 130 : 0;
    }

    private async Task<string> GatewayTurnAsync(GatewayClient client, ConnectedQueue queue, string text,
        IReadOnlyList<ChatAttachment> files, TurnCallbacks callbacks, CancellationToken token,
        GatewayQueueSnapshot? resume = null)
    {
        string id = queue.Mount.Id;
        var events = Channel.CreateUnbounded<GatewayEvent>();
        void Receive(GatewayEvent item)
        {
            if (item.SessionId == id)
                events.Writer.TryWrite(item);
        }

        void End(Exception problem) => events.Writer.TryComplete(problem);

        GatewayReceipt? receipt = null;
        queue.Follow.Clear();
        queue.Stopping = false;
        client.Received += Receive;
        client.Disconnected += End;
        try
        {
            if (resume != null)
            {
                // Subscribe before releasing work. A fast owner may finish before the RPC returns.
                await client.ResumeQueueAsync(resume, token);
                receipt = resume.Queued[0].AsReceipt(id);
                queue.Seen = queue.Seen?.Where(key => key != receipt.AdmissionId).ToArray();
                queue.Follow.AddRange(resume.Queued.Skip(1).Select(row => row.AsReceipt(id)));
            }
            else
                receipt = files.Count == 0 ? await client.SubmitAsync(id, text, cancellationToken: token) :
                    await client.SubmitImagesAsync(id, text, files, cancellationToken: token);
            if (receipt.Status is "rejected" or "cancelled" or "failed")
                throw new InvalidOperationException("The gateway declined this submission.");
            LiveUser();
            var answer = new StringBuilder();
            var updates = new WorkerUpdates(diagnostics);
            string[]? secrets = null;
            while (await NextGatewayEventAsync(client, queue, receipt, events.Reader, token) is { } item)
            {
                if (item.IsQueueSettlement && item.ReceiptId != receipt.AdmissionId)
                {
                    queue.Follow.RemoveAll(row => row.AdmissionId == item.ReceiptId);
                    queue.Seen = queue.Seen?.Where(key => key != item.ReceiptId).ToArray();
                    continue;
                }
                if (item.QueueHeld == true)
                    queue.Follow.Clear();
                if (item.Pending != null && queue.Follow.Count > 1)
                {
                    // A second viewer may have reordered the same admissions. Never adopt its new inputs.
                    var positions = item.Pending.Select(row => row.AdmissionId).ToArray();
                    if (queue.Follow.All(row => positions.Contains(row.AdmissionId)))
                        queue.Follow.Sort((a, b) => Array.IndexOf(positions, a.AdmissionId).CompareTo(Array.IndexOf(positions, b.AdmissionId)));
                }
                if ((item.IsQueueSettlement || item.ReceiptId != null) && item.ReceiptId != receipt.AdmissionId)
                    continue;
                if (item.Subagent is { } worker)
                {
                    if (_editor != null && !item.Replayed)
                        updates.Show([GatewayWorkerEvent(worker, secrets ??= TerminalSecrets())], _gatewayWatch);
                    continue;
                }
                if (item.Prompt is { } prompt)
                {
                    _editor?.DiscardTypeahead();
                    await GatewayQuestionAsync(client, prompt, token);
                    continue;
                }
                switch (item.Type)
                {
                    case "message.delta":
                        answer.Append(item.Text);
                        callbacks.Delta?.Invoke(item.Text);
                        break;
                    case "message.complete":
                        queue.Seen = queue.Seen?.Where(key => key != receipt.AdmissionId).ToArray();
                        var status = JsonField(item.Payload, "status");
                        if (queue.Stopping || item.IsQueueSettlement)
                        {
                            diagnostics.WriteLine("Gateway turn ended. Check /q for remaining messages.");
                            queue.Busy = true;
                            return answer.ToString();
                        }
                        if (status is "error" or "failed" or "interrupted" or "cancelled")
                            throw new InvalidOperationException("Gateway turn " + status + ".");
                        string final = item.Text.Length != 0 ? item.Text : answer.ToString();
                        if (queue.Follow.Count == 0)
                        {
                            queue.Busy = queue.Seen is { Length: > 0 };
                            return final;
                        }
                        if (_args.Has("no-stream") || answer.Length == 0) output.WriteLine(AssistantLabel() + Clean(final));
                        callbacks.Committed?.Invoke(new ChatMessage("user", ""));
                        answer.Clear();
                        receipt = queue.Follow[0];
                        queue.Follow.RemoveAt(0);
                        queue.Seen = queue.Seen?.Where(key => key != receipt.AdmissionId).ToArray();
                        diagnostics.WriteLine("Following the next queued gateway message.");
                        break;
                    case "session.snapshot" when item.Snapshot is { IsRunning: false } recovered:
                        return recovered.Messages.LastOrDefault(m => m.Role == "assistant")?.Content ??
                            throw new IOException("Resume the conversation to inspect its outcome.");
                    case "error" or "session.unavailable":
                        throw new IOException("The gateway could not complete this turn.");
                    case "tool.start":
                        callbacks.Warning?.Invoke("↳ " + item.Text);
                        break;
                }
            }
            throw new IOException("The gateway disconnected. Resume to check the result.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && receipt != null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try
            {
                if (client.SupportsQueueUpdates)
                {
                    var state = await client.ReadQueueAsync(id, timeout.Token);
                    if (state.ActiveAdmissionId == receipt.AdmissionId)
                        await client.InterruptAsync(state, holdQueue: true, timeout.Token);
                    else callbacks.Warning?.Invoke("The original turn is no longer active. No interrupt was sent.");
                }
                else await client.CancelAsync(receipt, timeout.Token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                callbacks.Warning?.Invoke("Could not confirm cancellation. Check the gateway before retrying.");
            }
            throw;
        }
        finally
        {
            client.Received -= Receive;
            client.Disconnected -= End;
            events.Writer.TryComplete();
        }
    }

    private static string? JsonField(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var item) &&
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private async Task GatewayQuestionAsync(GatewayClient client, GatewayPrompt prompt, CancellationToken token)
    {
        if (prompt.Kind == "approval")
        {
            bool canApprove = CanAsk && prompt.Choices.Contains("once") && !string.IsNullOrWhiteSpace(prompt.Text);
            if (canApprove && prompt.Payload.TryGetProperty("jobs", out var jobs) && jobs.ValueKind == JsonValueKind.Array &&
                jobs.GetArrayLength() > 0)
            {
                var selected = new List<int>();
                diagnostics.WriteLine(Clean(prompt.Text));
                foreach (var job in jobs.EnumerateArray())
                {
                    if (await ConfirmOnceAsync(job.GetRawText() + "\nAllow this job once?", token))
                        selected.Add(job.GetProperty("index").GetInt32());
                }
                if (selected.Count > 0)
                    await client.RespondApprovalAsync(prompt, "once", selected, token);
                else
                    await client.RespondAsync(prompt, "deny", token);
            }
            else
            {
                bool allow = canApprove && await ConfirmOnceAsync(prompt.Text + "\nAllow once?", token);
                await client.RespondAsync(prompt, allow ? "once" : "deny", token);
            }
            return;
        }

        if (prompt.IsServerRequest && prompt.Payload.TryGetProperty("questions", out var questions))
        {
            var answers = new Dictionary<string, string?>();
            foreach (var question in questions.EnumerateArray())
            {
                string[] choices = question.TryGetProperty("choices", out var options) && options.ValueKind == JsonValueKind.Array
                    ? options.EnumerateArray().Select(choice => choice.GetString() ?? "").ToArray() : [];
                var key = question.GetProperty("qid").GetString()!;
                answers[key] = await AskAsync(new(JsonField(question, "question") ?? "", choices, false), token);
            }
            await client.RespondQuestionsAsync(prompt, answers, token);
        }
        else
        {
            string? response = await AskAsync(new(prompt.Text, prompt.Choices, false), token);
            await client.RespondAsync(prompt, response ?? "", token);
        }
    }
}

using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed record Submission(string Id, string Draft, ChatAttachment[] Files);
    private readonly Dictionary<string, Submission> _submissions = [];
    private readonly Dictionary<ChatViewModel, string> _creationIds = [];
    private bool _requiresTicket;

    private void Gateway(object? sender, RoutedEventArgs e) => Run(GatewayAsync);

    internal async Task GatewayAsync()
    {
        RequireStoppedModel();
        RequireStoppedApi();
        if (_gateway is { } current)
        {
            var choice = await PickAsync(this, "Hermes gateway", ["Return to this device", "Reconnect", "Gateway status"]);
            if (choice == null) return;
            if (choice == "Reconnect")
            {
                if (_requiresTicket)
                {
                    var ticketSheet = new Sheet("Reconnect to Hermes", "Reconnect", 520, 285);
                    var ticket = Ui.Input(null, "New one-use gateway ticket");
                    ticket.PasswordChar = '●';
                    ticketSheet.Form.Children.Add(Ui.Field("Gateway ticket", ticket));
                    ticketSheet.Save = () => current.ReconnectAsync(ticket.Text?.Trim() ?? "", _lifetime.Token);
                    if (!await ticketSheet.OpenAsync(this, ticket, _lifetime.Token)) return;
                }
                else await current.ReconnectAsync(_lifetime.Token);
                ResetRemoteJobs();
                _current.Warning = null;
                if (_current.RoomId is { } room) await OpenGroupAsync(room);
                else if (_current.Id is { } id) await OpenAsync(id);
                else await RefreshAsync();
                RefreshHeader();
                return;
            }
            if (choice == "Gateway status")
            {
                await GatewayCommandAsync("/status");
                return;
            }
            if (!await CanLeaveDraftsAsync(disconnect: true)) return;
            _gateway = null;
            await current.DisposeAsync();
            ResetViews();
            var displayError = LoadPrivateDisplay();
            if (_host.Settings.LastSession is { } last && _host.Store.Get(last) != null) await OpenAsync(last);
            else await FreshAsync();
            if (displayError != null) _current.Warning = displayError;
            return;
        }

        if (_messagingTask is { IsCompleted: false })
            throw new InvalidOperationException("Stop messaging bots before switching connections.");
        RequireStoppedBackgroundTasks();
        if (_open.Values.Any(c => c.Busy))
            throw new InvalidOperationException("Finish active local turns before switching connections.");
        if (_open.Values.Append(_current).Any(c => c.Files.Count > 0) || _fresh?.Files.Count > 0)
            throw new InvalidOperationException("Send or remove pending attachments before switching connections.");
        var sheet = new Sheet("Connect to Hermes", "Connect", 580, 540);
        var mode = new ComboBox { ItemsSource = new[] { "Installed Hermes CLI", "Native .NET server", "WebSocket ticket", "Remote Hermes server", "SSH gateway" }, SelectedIndex = 0 };
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var remote = new RemoteConnectionEditor(connect.Token);
        var ssh = new SshGatewayEditor();
        var addresses = new GatewayAddressPanel(_host.Profile, sheet, mode, remote, ssh, connect.Token);
        var executable = Ui.Input(_host.Settings.GatewayExecutable ?? "hermes", "Hermes executable");
        var profile = Ui.Input(_host.Settings.GatewayProfile, "Default profile");
        var local = new StackPanel { Spacing = 14 };
        local.Children.Add(Ui.Field("Executable", executable, "Runs the selected CLI to start or attach to its shared local gateway."));
        local.Children.Add(Ui.Field("Hermes profile", profile));
        var origin = Ui.Input("http://127.0.0.1:8642", "Server address");
        var secret = Ui.Input(null, "Ticket or API server key");
        secret.PasswordChar = '●';
        origin.PropertyChanged += (_, change) => { if (change.Property == TextBox.TextProperty) secret.Text = ""; };
        var network = new StackPanel { Spacing = 14, IsVisible = false };
        network.Children.Add(Ui.Field("Endpoint", origin));
        network.Children.Add(Ui.Field("Credential", secret, "Held in memory only. Use a single-use ticket for WebSocket connections."));
        mode.SelectionChanged += (_, _) =>
        {
            local.IsVisible = mode.SelectedIndex == 0;
            network.IsVisible = mode.SelectedIndex is 1 or 2;
            remote.Form.IsVisible = mode.SelectedIndex == 3;
            ssh.Form.IsVisible = mode.SelectedIndex == 4;
            ssh.Start.IsChecked = false;
            addresses.Save.IsVisible = mode.SelectedIndex is 3 or 4;
            remote.ClearCredentials();
            sheet.Height = remote.Form.IsVisible || ssh.Form.IsVisible ? 810 : 540;
            origin.Text = mode.SelectedIndex == 1 ? "http://127.0.0.1:8642" : "wss://";
            secret.Text = "";
        };
        sheet.Form.Children.Add(Ui.Label("Use your existing agent, models, skills and conversation history. The gateway owns these sessions.", "muted"));
        sheet.Form.Children.Add(addresses.Picker);
        sheet.Form.Children.Add(Ui.Field("Connection", mode));
        sheet.Form.Children.Add(local);
        sheet.Form.Children.Add(network);
        sheet.Form.Children.Add(remote.Form);
        sheet.Form.Children.Add(ssh.Form);
        sheet.Form.Children.Add(addresses.Save);
        var client = new GatewayClient();
        sheet.Closed += (_, _) => connect.Cancel();
        sheet.Save = async () =>
        {
            sheet.Form.IsEnabled = false;
            try { await ConnectAsync(); }
            finally { sheet.Form.IsEnabled = true; }
        };
        async Task ConnectAsync()
        {
            string? name = string.IsNullOrWhiteSpace(profile.Text) ? null : profile.Text.Trim();
            if (mode.SelectedIndex == 0)
            {
                await client.ConnectLocalAsync(executable.Text!.Trim(), name, cancellationToken: connect.Token);
                _host.Configure(_host.Settings with { GatewayExecutable = executable.Text.Trim(), GatewayProfile = name });
            }
            else if (mode.SelectedIndex == 1)
                await client.ConnectNativeAsync(new Uri(origin.Text!), secret.Text ?? "", connect.Token);
            else if (mode.SelectedIndex == 2)
                await client.ConnectAsync(new Uri(origin.Text!), secret.Text ?? "", connect.Token);
            else if (mode.SelectedIndex == 3) await remote.ConnectAsync(client, connect.Token);
            else if (mode.SelectedIndex == 4) await ssh.ConnectAsync(client, connect.Token);
            else throw new InvalidOperationException("Choose a connection type.");
        }
        if (!await sheet.OpenAsync(this, mode, _lifetime.Token))
        {
            await client.DisposeAsync();
            return;
        }
        await UseGatewayAsync(client, mode.SelectedIndex == 2);
    }

    internal async Task UseGatewayAsync(GatewayClient client, bool requiresTicket = false)
    {
        RequireStoppedModel();
        RequireStoppedBackgroundTasks();
        if (_messagingTask is { IsCompleted: false })
            throw new InvalidOperationException("Stop messaging bots before switching connections.");
        await SaveDraftAsync(_current);
        if (!await CanDiscardHistoryEditsAsync())
        {
            await client.DisposeAsync();
            return;
        }
        ResetViews();
        _gateway = client;
        ApplyDisplay(true, true);
        _requiresTicket = requiresTicket;
        client.Received += ev => Dispatcher.UIThread.Post(() =>
        {
            if (_gateway == client && !_closing) Run(() => ProjectAsync(client, ev));
        });
        client.Disconnected += _ => Dispatcher.UIThread.Post(() =>
        {
            if (_gateway != client || _closing) return;
            ResetRemoteJobs();
            foreach (var chat in _open.Values.Concat(_rooms.Values.Select(r => r.Chat)))
            {
                chat.Busy = false;
                chat.CanSteer = false;
                chat.CanPost = false;
            }
            RetireRequests();
            _remoteCards?.Children.Clear();
            _current.Warning = "Disconnected. Reconnect from the gateway menu to check the last turn.";
            RefreshHeader();
        });
        await FreshAsync();
    }

    private void ResetViews()
    {
        EndLiveView();
        if (_fresh != null) _fresh.Browser = null;
        foreach (var chat in _open.Values) chat.Browser = null;
        HideInspector();
        _resumeList = null;
        CollapseSplit();
        ResetRemoteJobs();
        _jobLabels.Clear();
        _personalities.Clear();
        ++_openRequest;
        ++_listRequest;
        _projectFilter = null;
        _namedProjectId = null;
        _rowLimit = PageSize;
        _open.Clear();
        _historyEdits.Clear();
        ResetTabRecovery();
        _tabs.Clear();
        _chatTints.Clear();
        _updatedTabs.Clear();
        _unreadReports = 0;
        InboxUnread.IsVisible = false;
        _tabNames.Clear();
        Tabs.Children.Clear();
        _groupTimer.Stop();
        _rooms.Clear();
        _submissions.Clear();
        _corrections.Clear();
        _observedInputs.Clear();
        _creationIds.Clear();
        RetireRequests(all: true);
        RequestCenter.Content = null;
        _fresh = null;
        _current.PropertyChanged -= DraftChanged;
        _current = new();
        PrimaryPane.DataContext = DataContext = _current;
        Recent.ItemsSource = Pinned.ItemsSource = null;
    }

    // Post the baseline before the gateway releases queued events to the UI dispatcher.
    // Await the UI operation separately, without holding the gateway's projection lock.
    private async Task<ChatViewModel?> MountChatAsync(GatewayClient client, string id, Func<bool>? current = null,
        bool resetHistory = false, Func<Action<GatewaySnapshot>, Task<GatewaySnapshot>>? open = null)
    {
        var token = _lifetime.Token;
        var installed = new TaskCompletionSource<ChatViewModel?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Install(GatewaySnapshot snapshot) =>
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (token.IsCancellationRequested || _closing || _gateway != client || current?.Invoke() == false)
                    {
                        installed.TrySetResult(null);
                        return;
                    }
                    if (resetHistory && _open.TryGetValue(snapshot.Id, out var chat))
                    {
                        chat.ShowLatest();
                        chat.Following = true;
                    }
                    installed.TrySetResult(Apply(snapshot));
                }
                catch (Exception ex) { installed.TrySetException(ex); }
            });
        if (open != null) await open(Install);
        else await client.ResumeRecentAsync(id, cancellationToken: token, beforeEvents: Install);
        return await installed.Task.WaitAsync(token);
    }

    private ChatViewModel Apply(GatewaySnapshot snapshot)
    {
        if (!_open.TryGetValue(snapshot.Id, out var chat))
        {
            chat = new ChatViewModel { Remote = true, Id = snapshot.Id };
            _open[snapshot.Id] = chat;
        }
        chat.Title = snapshot.Title;
        chat.Model = snapshot.Model;
        chat.Workspace = snapshot.Cwd;
        SetRemotePlan(chat, snapshot.TodoState);
        chat.CanPost = true;
        chat.Busy = snapshot.IsRunning || !snapshot.QueueHeld && snapshot.Pending.Count > 0 &&
            !snapshot.Pending.Any(row => row.Status == "unknown");
        chat.WorkerVersion++;
        chat.RemoteGeneration = snapshot.ExecutionGeneration;
        if (snapshot.IsRunning && _gateway?.SupportsSubagents == true) chat.WorkerLabel = "Subagents";
        if (snapshot.Rewound)
        {
            chat.ShowLatest();
            chat.Following = true;
        }
        chat.CanSteer = snapshot.IsRunning;
        UpdateQueue(chat, snapshot.Pending, snapshot.QueueHeld);
        chat.LoadConnectedWindow(snapshot);
        // The gateway can finish before returning a direct-steer receipt. Main may
        // record the correction only in display_metadata, without a message.start.
        if (chat.Submitting && !_corrections.ContainsKey(snapshot.Id))
            foreach (var id in snapshot.SubmissionIds.Values.TakeLast(64)) AcknowledgeCorrection(chat, id);
        if (_corrections.TryGetValue(snapshot.Id, out var correction))
        {
            if (snapshot.SubmissionIds.Values.Contains(correction.Id)) AcknowledgeCorrection(chat, correction.Id);
            else if (!snapshot.IsRunning) RejectCorrection(chat);
        }
        if (_submissions.TryGetValue(snapshot.Id, out var unknown))
        {
            if (snapshot.Pending.Any(p => p.InputId == unknown.Id) || snapshot.SubmissionIds.Values.Contains(unknown.Id))
                Acknowledge(chat, unknown);
            else chat.Warning = "Review the transcript before retrying. The previous submission was not acknowledged.";
        }
        RetireRequests();
        foreach (var prompt in snapshot.Prompts)
            Run(() => RemotePromptAsync(_gateway!, chat, prompt, restored: true));
        if (chat == _current && _remoteCards != null) Run(() => LoadRemoteControlsAsync(chat));
        return chat;
    }

    private async Task<string> EnsureRemoteAsync(ChatViewModel chat, GatewayClient client)
    {
        if (chat.Id != null) return chat.Id;
        if (!_creationIds.TryGetValue(chat, out var intent))
            _creationIds[chat] = intent = Guid.NewGuid().ToString("N");
        var state = await client.CreateAsync(requestId: intent, cancellationToken: _lifetime.Token);
        if (_gateway != client) throw new OperationCanceledException();
        _creationIds.Remove(chat);
        chat.Id = state.Id;
        chat.Model = state.Model;
        chat.Workspace = state.Cwd;
        SetRemotePlan(chat, state.TodoState);
        _open[state.Id] = chat;
        AdoptDraftTab(chat);
        _fresh = null;
        return state.Id;
    }

    private void Acknowledge(ChatViewModel chat, Submission submitted)
    {
        if (chat.Id == null || _submissions.GetValueOrDefault(chat.Id)?.Id != submitted.Id) return;
        if (chat.Draft == submitted.Draft) chat.Draft = "";
        foreach (var file in submitted.Files) chat.Files.Remove(file);
        _submissions.Remove(chat.Id);
    }

    private async Task SubmitRemoteAsync(ChatViewModel chat, string text)
    {
        if (chat.NeedsRecovery)
        {
            chat.Warning = RecoveryRequired;
            return;
        }
        var client = _gateway ?? throw new InvalidOperationException("Connect to the gateway first.");
        var files = chat.Files.ToArray();
        var originalDraft = chat.Draft;
        chat.ShowLatest();
        chat.Following = true;
        chat.Busy = true;
        chat.Activity = "Submitting…";
        try
        {
            var id = await EnsureRemoteAsync(chat, client);
            var submission = _submissions.GetValueOrDefault(id);
            if (submission != null && (submission.Draft != originalDraft || !files.SequenceEqual(submission.Files)))
            {
                if (!await ConfirmAsync("Unconfirmed submission",
                    "The gateway may have accepted your previous message. Send this changed message as a new request?", "Send new"))
                {
                    chat.Busy = false;
                    return;
                }
                submission = null;
            }
            submission ??= new Submission(Guid.NewGuid().ToString("N"), originalDraft, files);
            _submissions[id] = submission;
            foreach (var file in files.Where(f => f.MediaType.StartsWith("text/")))
                text += $"\n\nAttached file {file.Name}\n" + Encoding.UTF8.GetString(Convert.FromBase64String(file.DataBase64));
            var images = files.Where(f => f.MediaType.StartsWith("image/")).ToArray();
            var receipt = images.Length == 0
                ? await client.SubmitAsync(id, text, submission.Id, _lifetime.Token)
                : await client.SubmitImagesAsync(id, text, images, submission.Id, _lifetime.Token);
            if (receipt.Status == "unknown" || receipt.Outcome == "unknown")
            {
                chat.Busy = false;
                chat.Warning = "The gateway lost the outcome. Review the transcript. Edit the draft to start a new request.";
                return;
            }
            if (receipt.Status is "rejected" or "failed")
                throw new InvalidOperationException("The gateway declined this turn.");
            Acknowledge(chat, submission);
            if (receipt.Status == "terminal" && _gateway == client)
            {
                if (await MountChatAsync(client, id) == null) return;
                if (receipt.Outcome is "failed" or "interrupted" or "cancelled")
                    chat.Warning = $"The submitted turn was {receipt.Outcome}.";
            }
            if (chat.Busy && chat.Activity == "Submitting…") chat.Activity = "Waiting for Hermes…";
            if (_current == chat) RefreshHeader();
            await RefreshAsync();
        }
        catch (GatewayRpcException ex) when (ex.Message == "queue_held")
        {
            chat.Busy = false;
            if (chat.Id != null) _submissions.Remove(chat.Id);
            chat.Warning = "Review the held queue and resume or cancel its messages before sending. Your draft was kept.";
        }
        catch (GatewaySubmissionException ex)
        {
            chat.Busy = false;
            chat.CanPost = false;
            chat.Warning = ex.Message + " Reconnect to check its status.";
        }
        catch
        {
            chat.Busy = false;
            if (chat.Id != null) _submissions.Remove(chat.Id);
            throw;
        }
    }

    private async Task ProjectAsync(GatewayClient client, GatewayEvent item)
    {
        if (item.Type == "groups.changed")
        {
            RefreshActiveGroup();
            return;
        }
        if (_pendingRequests.Count != 0) RetireRequests();
        if (item.Type is "request.cancel" or "approval.settled" or "clarify.settled") return;
        if (item.Type == "sessions.changed")
        {
            _queryTimer.Stop();
            _queryTimer.Start();
            return;
        }
        if (item.SessionId is not { } id || !_open.TryGetValue(id, out var chat)) return;
        if (item.Subagent != null)
        {
            if (item.Type != "subagent.tool") chat.WorkerVersion++;
            chat.WorkerLabel = "Subagents";
            return;
        }
        if (item.Prompt != null)
        {
            await RemotePromptAsync(client, chat, item.Prompt);
            return;
        }
        if (item.IsQueueSettlement) return;
        if (item.InterruptedSequence is { } sequence) chat.MarkInterrupted(new HashSet<long> { sequence });
        if (item.Pending != null || item.QueueHeld.HasValue)
            UpdateQueue(chat, item.Pending ?? chat.Pending, item.QueueHeld ?? chat.QueueHeld);
        switch (item.Type)
        {
            case "session.control.update" when item.Control != null:
                DrawRemoteControls(client, chat, item.Control);
                break;
            case "todo.updated" when item.TodoState != null:
                SetRemotePlan(chat, item.TodoState);
                break;
            case "session.snapshot" when item.Snapshot != null:
                var restored = Apply(item.Snapshot);
                if (_current == chat && restored != chat) Select(restored);
                break;
            case "message.start":
                chat.RemoteGeneration = item.ExecutionGeneration ?? chat.RemoteGeneration;
                if (item.Payload.TryGetProperty("user_submission_id", out var input) && input.ValueKind == JsonValueKind.String)
                    AcknowledgeCorrection(chat, input.GetString()!);
                chat.CanSteer = true;
                UpdateQueue(chat, chat.Pending, false);
                if (_submissions.TryGetValue(id, out var submitted) &&
                    item.Payload.TryGetProperty("user_submission_id", out var submissionId) &&
                    submissionId.ValueKind == JsonValueKind.String && submissionId.GetString() == submitted.Id)
                    Acknowledge(chat, submitted);
                chat.Busy = true;
                chat.Activity = "Thinking…";
                if (item.Text.Length > 0) chat.Commit(new("user", item.Text));
                break;
            case "status.update":
                if (item.Payload.TryGetProperty("submission_id", out var failed) && failed.ValueKind == JsonValueKind.String &&
                    _corrections.GetValueOrDefault(id)?.Id == failed.GetString()) RejectCorrection(chat);
                break;
            case "message.delta": chat.Stream(item.Text); break;
            case "message.interim": chat.Commit(new("assistant", item.Text)); break;
            case "thinking.delta": chat.Activity = "Thinking…"; break;
            case "tool.start": chat.Activity = "Running " + item.Text + "…"; break;
            case "tool.complete":
                chat.Commit(new("tool", item.Text, ToolName: item.Payload.TryGetProperty("name", out var name) ? name.GetString() : null));
                break;
            case "message.complete":
                RetireRequests(ended: chat);
                chat.Activity = "Updating history…";
                if (item.Text.Length > 0) chat.Commit(new("assistant", item.Text));
                if (item.Payload.TryGetProperty("status", out var status) && status.GetString() is "error" or "interrupted")
                    chat.Warning = item.Payload.TryGetProperty("error", out var why) ? why.ToString() : "The turn was interrupted.";
                // Resume the canonical transcript to pick up server row IDs and any deduplicated interim or queued state.
                try { if (await MountChatAsync(client, id) == null) return; }
                catch { chat.Busy = false; throw; }
                if (_gateway != client) return;
                MarkUpdated(chat);
                await RefreshAsync();
                break;
            case "error":
            case "session.unavailable":
                RetireRequests(ended: chat);
                chat.Warning = item.Text;
                chat.Busy = false;
                break;
        }
        if (_current == chat)
        {
            if (item.Type is "message.complete" or "session.snapshot" or "message.start") RefreshHeader();
            Chat.Follow();
        }
    }

    private async Task RemotePromptAsync(GatewayClient client, ChatViewModel chat, GatewayPrompt prompt, bool restored = false)
    {
        var owner = new RequestOwner(_host, chat, prompt.SessionId, Gateway: client, Prompt: prompt) { RequireReview = restored };
        if (!RequestCurrent(owner)) return;
        var token = _lifetime.Token;
        try
        {
            if (prompt.Kind == "approval")
            {
                var allow = prompt.Choices.Contains("once") && await ApproveAsync(chat,
                    new("Gateway", "Allow this request once?", prompt.Text), token, owner);
                if (!RequestCurrent(owner)) return;
                if (allow && prompt.Payload.TryGetProperty("jobs", out var jobs) && jobs.ValueKind == JsonValueKind.Array && jobs.GetArrayLength() > 0)
                    await client.RespondApprovalAsync(prompt, "once", jobs.EnumerateArray().Select(j => j.GetProperty("index").GetInt32()).ToArray(), token);
                else await client.RespondAsync(prompt, allow ? "once" : "deny", token);
            }
            else if (prompt.IsServerRequest && prompt.Payload.TryGetProperty("questions", out var questions))
            {
                Dictionary<string, string?> answers = [];
                foreach (var q in questions.EnumerateArray())
                {
                    string[] options = q.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
                        ? choices.EnumerateArray().Select(c => c.GetString() ?? "").ToArray() : [];
                    var question = new Question(q.GetProperty("question").GetString() ?? "", options,
                        q.TryGetProperty("multi_select", out var multi) && multi.ValueKind == JsonValueKind.True);
                    answers[q.GetProperty("qid").GetString()!] = await AskAsync(chat, question, token, owner);
                }
                if (!RequestCurrent(owner)) return;
                await client.RespondQuestionsAsync(prompt, answers, token);
            }
            else
            {
                var answer = await AskAsync(chat, new(prompt.Text, prompt.Choices, false), token, owner);
                if (!RequestCurrent(owner)) return;
                await client.RespondAsync(prompt, answer ?? "", token);
            }
        }
        catch (InvalidOperationException) when (!RequestCurrent(owner)) { }
    }

    private async Task GatewayCommandAsync(string command)
    {
        if (_current.IsGroup) throw new InvalidOperationException("Select a single agent chat to send gateway commands.");
        var chat = _current;
        var client = _gateway ?? throw new InvalidOperationException("Connect to Hermes first.");
        var id = await EnsureRemoteAsync(chat, client);
        var response = await client.SlashAsync(id, command, _lifetime.Token);
        string rendered = response.TryGetProperty("text", out var text) ? text.ToString()
            : response.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.String ? output.GetString()!
            : response.TryGetProperty("goal_resume", out _) || response.TryGetProperty("type", out var kind) && kind.ToString() == "send"
                ? "The gateway requested a follow-up. No prompt was sent. Check Chat activity before continuing."
                : JsonSerializer.Serialize(response, new JsonSerializerOptions { WriteIndented = true });
        await ShowTextAsync(command.Split(' ')[0], rendered);
        if (chat == _current) await OpenAsync(id);
    }
}

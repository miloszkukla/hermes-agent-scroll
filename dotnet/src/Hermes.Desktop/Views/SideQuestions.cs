using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private SideQuestionPanel? _sideQuestion;

    private Task OpenSideQuestionAsync(ChatViewModel chat, string? draft = null)
    {
        if (_current != chat || _closing) return Task.CompletedTask;
        string question = draft?.TrimStart()[4..].Trim() ?? "";
        if (IsSavedGoalControl(question))
        {
            chat.Warning = GoalContractHint;
            return Task.CompletedTask;
        }
        if (question == "--cancel")
        {
            if (_sideQuestion?.Cancel() == true) chat.Draft = "";
            else chat.Warning = "No side question is waiting for an answer.";
            return Task.CompletedTask;
        }
        if (chat.Id is not { } id || chat.IsGroup || chat.Removed || chat.ApiManaged || chat.Archived ||
            chat.RunsLocalModel || !chat.HasComposer)
        {
            chat.Warning = chat.RunsLocalModel ? "Side questions are unavailable for local GGUF chats." :
                "Choose a saved, active direct conversation before asking a side question.";
            return Task.CompletedTask;
        }
        if (chat.Remote && (_gateway?.IsConnected != true || _gateway.SupportsSideQuestions == false))
        {
            chat.Warning = "Side questions are unavailable on this connection. The question stayed on this device.";
            return Task.CompletedTask;
        }
        if (draft != null && chat.Files.Count != 0)
        {
            chat.Warning = "Side questions take text only. Your draft and attachments are still here.";
            return Task.CompletedTask;
        }
        if (_sideQuestion == null)
        {
            if (OpenInspector("Side question") is not { } panel) return Task.CompletedTask;
            _sideQuestion = new(this, chat, id, _host, _gateway, _inspectorStop!.Token);
            _sideQuestion.Draw(panel);
        }
        _sideQuestion.Open(question, draft);
        return Task.CompletedTask;
    }

    private sealed class SideQuestionPanel(MainWindow window, ChatViewModel chat, string id, AgentHost host,
        GatewayClient? gateway, CancellationToken lifetime)
    {
        private readonly TextBox _input = Ui.Input(null, "Ask about the conversation so far", 4);
        private readonly TextBlock _status = Ui.Label("", "muted");
        private readonly SelectableTextBlock _answer = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 22 };
        private readonly StackPanel _actions = new() { Spacing = 8 };
        private readonly StackPanel _result = new() { Spacing = 10, IsVisible = false };
        private CancellationTokenSource? _stop;
        private string? _draft;
        internal bool Running => _stop != null;
        private bool Current => !lifetime.IsCancellationRequested && window._sideQuestion == this && !window._closing &&
            window._current == chat && window._host == host && window._gateway == gateway && chat.Id == id && !chat.Removed;
        private bool Shared => gateway != null && !gateway.PrivateSideReplies;

        internal void Draw(StackPanel panel)
        {
            panel.Children.Add(Ui.Label(gateway == null ? "ON THIS DEVICE" : "ON THE GATEWAY", "signal"));
            panel.Children.Add(Ui.Label(Shared ?
                "This gateway may share the question and answer with other viewers of this chat. Review before sending." :
                "Ask about recent messages without adding a turn. This answer stays in the panel. Closing it clears the answer."));
            panel.Children.Add(Ui.Label("Text only. The main turn continues. A separate model request can incur charges.", "muted"));
            panel.Children.Add(_input);
            _input.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
                {
                    e.Handled = true;
                    window.Run(AskAsync);
                }
            };
            panel.Children.Add(_actions);
            panel.Children.Add(_status);
            panel.Children.Add(_result);
            var copy = Ui.Button("Copy answer", (sender, _) =>
                window.Run(() => Ui.CopyAsync((Button)sender!, _answer.Text ?? "")), "compact");
            _result.Children.Add(new Separator());
            _result.Children.Add(Ui.Columns(Ui.Label("ANSWER", "signal"), copy, "*,Auto"));
            _result.Children.Add(_answer);
            Idle();
        }

        private void Idle()
        {
            _actions.Children.Clear();
            _input.IsReadOnly = false;
            _actions.Children.Add(Ui.Button(Shared ? "Ask on gateway" : "Ask separately",
                (_, _) => window.Run(AskAsync), "primary"));
        }

        internal void Open(string text, string? draft)
        {
            if (!Current) return;
            if (_stop != null)
            {
                _status.Text = "Wait for the current side answer or cancel it first.";
                return;
            }
            if (text.Length > 0)
            {
                _draft = draft;
                _input.Text = text;
                if (!Shared)
                {
                    window.Run(AskAsync);
                    return;
                }
            }
            else if (draft != null && chat.Draft == draft) chat.Draft = "";
            _input.Focus();
        }

        internal bool Cancel()
        {
            if (_stop == null || _stop.IsCancellationRequested) return false;
            _stop.Cancel();
            return true;
        }

        private async Task AskAsync()
        {
            if (_stop != null || !Current) return;
            var question = _input.Text?.Trim() ?? "";
            if (IsSavedGoalControl(question))
            {
                _status.Text = GoalContractHint;
                return;
            }
            if (question.Length == 0 || question.Length > 4000 || Encoding.UTF8.GetByteCount(question) > 8192 ||
                WorkspaceReferences.HasReferences(question) || question.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            {
                _status.Text = "Enter a text-only question without file references. Use up to 4,000 characters and 8,192 UTF-8 bytes.";
                return;
            }
            if (chat.Archived || chat.RunsLocalModel || !chat.CanPost || !chat.HasComposer ||
                gateway != null && !gateway.IsConnected)
            {
                _status.Text = "This conversation is unavailable. Reopen it and try again.";
                return;
            }
            if (gateway == null && (host.Pause.IsPaused || host.ReviewProvider(id).NeedsConfirmation))
            {
                _status.Text = host.Pause.IsPaused ? "New work is paused." : "Review the provider for this conversation first.";
                return;
            }
            if (gateway != null && host.RedactCredentials(question) != question)
            {
                _status.Text = "Remove sensitive values before sending a question to the gateway.";
                return;
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _stop = stop;
            _input.IsReadOnly = true;
            _result.IsVisible = false;
            _answer.Text = "";
            _status.Text = "Waiting for a side answer…";
            _actions.Children.Clear();
            _actions.Children.Add(Ui.Button("Cancel question", (_, _) => Cancel(), "outline"));
            try
            {
                string text;
                if (gateway == null)
                {
                    Task<string> request = await Task.Factory.StartNew(() => host.AskSideQuestionAsync(id, question, stop.Token),
                        stop.Token, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
                    if (!request.IsFaulted && !request.IsCanceled) ClearSubmittedDraft(question);
                    text = await request;
                }
                else
                {
                    var reply = await gateway.AskSideQuestionAsync(id, question, stop.Token);
                    if (reply.SessionId != id) throw new InvalidDataException("This answer belongs to another conversation.");
                    text = reply.Text;
                    ClearSubmittedDraft(question);
                }
                stop.Token.ThrowIfCancellationRequested();
                if (!Current) return;
                _answer.Text = host.RedactCredentials(text);
                _result.IsVisible = true;
                _status.Text = "Answered separately. Your conversation is unchanged.";
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                if (Current) _status.Text = gateway == null ? "Side question cancelled." :
                    "Stopped waiting. The owner may still complete the request.";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!Current) return;
                _status.Text = ex switch
                {
                    GatewayRpcException rpc when rpc.Code == -32601 => "This owner does not support side questions.",
                    GatewayRpcException => "The gateway declined this side question.",
                    _ when gateway != null => "No confirmed answer. The owner may still be working. Reconnecting will not send it again.",
                    _ => Ui.Error(ex)
                };
            }
            finally
            {
                _stop = null;
                if (Current) Idle();
            }
        }

        private void ClearSubmittedDraft(string question)
        {
            if (!Current || _draft == null || chat.Draft != _draft || _draft.TrimStart()[4..].Trim() != question) return;
            chat.Draft = "";
            _draft = null;
        }
    }
}

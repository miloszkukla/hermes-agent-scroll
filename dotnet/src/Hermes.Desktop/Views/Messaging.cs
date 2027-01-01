using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Context;
using Hermes.Messaging;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private Task? _messagingTask;
    private CancellationTokenSource? _messagingStop;
    private readonly Queue<string> _botLog = [];
    private string? _botModel;

    private void Messaging(object? sender, RoutedEventArgs e) => Run(MessagingAsync);

    internal async Task MessagingAsync()
    {
        if (_gateway != null)
            throw new InvalidOperationException("Return to this device to manage local messaging bots.");
        var host = _host;
        bool active = _messagingTask is { IsCompleted: false };
        var settings = host.Settings;
        var sheet = new Sheet("Messaging bots", null, 670, 690);
        var platforms = Array.Empty<string>();
        try { platforms = MessagingHost.ConfiguredPlatforms(settings.Transcription).ToArray(); }
        catch (Exception ex) { sheet.Fail(ex); }
        var state = Ui.Label(active ? "LISTENING" : "STOPPED", "signal");
        sheet.Form.Children.Add(Ui.Columns(state, Ui.Label(host.Profile.Name, "section"), "*,Auto"));
        bool handoff = false, status = false;
        if (CanManageProfile(_current, host))
            sheet.Form.Children.Add(Ui.Row(
                Ui.Button("Platform status", (_, _) => { status = true; sheet.Close(); }, "outline"),
                Ui.Button("Telegram handoff", (_, _) => { handoff = true; sheet.Close(); }, "outline")));
        sheet.Form.Children.Add(Ui.Label("Configured platforms", "section"));
        sheet.Form.Children.Add(Ui.Label(platforms.Length == 0 ? "No messaging bots configured." : string.Join("   ·   ", platforms)));
        sheet.Form.Children.Add(Ui.Label("Hermes can reply to allowed senders by email or on Telegram, Discord, Slack, Matrix, Mattermost, Signal and WhatsApp. Set credentials and explicit sender allowlists in the process environment. Signal and WhatsApp require local bridges. See docs/Messaging.md.", "muted"));
        sheet.Form.Children.Add(new Separator());
        sheet.Form.Children.Add(Ui.Label("Provider route", "section"));
        string route = $"{settings.Model}  ·  {settings.BaseUrl}";
        sheet.Form.Children.Add(Ui.Label(active ? _botModel ?? route : route));
        var voice = platforms.Contains("telegram") && MessagingHost.TelegramVoiceEnabled && settings.Transcription is { } speech
            ? $"Telegram voice notes from allowed senders go to {speech.BaseUrl} for transcription using {speech.Model}. The model receives the transcript."
            : "";
        if (voice.Length > 0) sheet.Form.Children.Add(Ui.Label(voice, "muted"));
        sheet.Form.Children.Add(Ui.Label("Replies are automatic while bots are running. Messages and each sender’s own history go to the model. Bots have no access to this chat’s files, tools or private notes. Bots use the provider’s environment key. Restart them to use changed settings.", "muted"));
        var log = Ui.Label("", "muted");
        sheet.Form.Children.Add(log);
        var action = Ui.Button(active ? "Stop bots" : "Start bots", async (_, _) =>
        {
            if (_messagingTask is { IsCompleted: false } running)
            {
                if (_messagingStop != null) await _messagingStop.CancelAsync();
                await running;
                if (sheet.IsVisible) sheet.Close();
                return;
            }
            if (active) { sheet.Close(); return; }
            try
            {
                if (string.IsNullOrWhiteSpace(settings.Model))
                    throw new InvalidOperationException("Choose a model in Settings first.");
                settings.Provider();
                var confirm = new Sheet("Start automatic replies?", "Start bots", 540, voice.Length > 0 ? 490 : 360);
                confirm.Form.Children.Add(Ui.Label("Start " + string.Join(", ", platforms) + " with " + route +
                    "? Authorized senders will receive automatic replies. Provider charges may apply. Stop bots here or close the app to disconnect."));
                if (voice.Length > 0) confirm.Form.Children.Add(Ui.Label(voice));
                if (!await confirm.OpenAsync(sheet, confirm.Cancel, _lifetime.Token)) return;
                if (_closing || host != _host || _messagingTask is { IsCompleted: false }) return;
                _botModel = route;
                _messagingStop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _messagingTask = ListenAsync(host.Profile, settings, _messagingStop);
                sheet.Close();
            }
            catch (Exception ex) { sheet.Fail(ex); }
        }, active ? "danger" : "primary");
        action.IsEnabled = active || platforms.Length > 0;
        sheet.Actions.Children.Insert(0, action);
        void Update()
        {
            state.Text = _messagingTask is { IsCompleted: false } ? "RUNNING" : "STOPPED";
            log.Text = string.Join("\n", _botLog);
            if (active && _messagingTask?.IsCompleted == true) action.IsEnabled = false;
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Update();
        try
        {
            Update();
            timer.Start();
            await sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token);
        }
        finally { timer.Stop(); }
        if (handoff && host == _host && !_closing) await TransferAsync(_current);
        if (status && host == _host && !_closing) await ProfileControlAsync(_current, "/platforms");
    }

    private async Task ListenAsync(Profile profile, Preferences settings, CancellationTokenSource stop)
    {
        void Log(string message)
        {
            if (profile != _host.Profile) return;
            while (_botLog.Count >= 8) _botLog.Dequeue();
            _botLog.Enqueue($"{DateTime.Now:HH:mm}   {SecretRedactor.Redact(message)}");
        }

        BotsButton.Classes.Set("selected", true);
        ToolTip.SetTip(BotsButton, "Messaging bots running");
        _botLog.Clear();
        Log("Starting bots.");
        try
        {
            var pause = new DispatchPause(profile);
            bool IsPaused() => pause.IsPaused;
            var routes = new MessagingConversations(profile.Home, settings, isPaused: IsPaused, transferOwner: _host);
            await Task.Run(() => MessagingHost.RunAsync(Path.Combine(profile.Home, "messaging.db"),
                routes.CreateAsync, routes.RespondAsync, stop.Token, text => Dispatcher.UIThread.Post(() => Log(text)),
                transcription: settings.Transcription, usage: routes.UsageAsync, control: routes.ControlAsync,
                isPaused: IsPaused, transfer: routes.TransferAsync), stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var detail = "Messaging stopped. " + Ui.Error(ex);
            Log(detail);
            if (!_closing && profile == _host.Profile) _current.Warning = detail;
        }
        finally
        {
            _messagingStop = null;
            stop.Dispose();
            Log("Bots stopped.");
            BotsButton.Classes.Set("selected", false);
            ToolTip.SetTip(BotsButton, "Messaging bots");
        }
    }
}

using Avalonia.Controls;
using Avalonia.Threading;
using Hermes.Portal;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private StackPanel PortalOptions(Sheet owner, TextBox url, Action usePortal)
    {
        var panel = new StackPanel { Spacing = 6 };
        var note = Ui.Label("", "muted");
        var portal = _host.Portal;
        var signOut = new Button { Content = "Sign out", Classes = { "flat" } };
        var signIn = new Button { Content = "Sign in to Nous Portal", Classes = { "outline" } };
        signOut.Click += (_, _) => { portal.SignOut(); Refresh(); };
        signIn.Click += async (_, _) =>
        {
            try
            {
                if (!portal.IsSignedIn && !await SignInAsync(owner, portal)) return;
                usePortal();
            }
            catch (Exception ex) { owner.Fail(ex); }
            finally { Refresh(); }
        };
        void Refresh()
        {
            bool active = portal.IsSignedIn;
            panel.IsVisible = active || NousPortal.IsInferenceEndpoint(url.Text?.Trim());
            signOut.IsVisible = active;
            signIn.Content = active ? "Use signed-in Nous account" : "Sign in to Nous Portal";
            note.Text = active ? "Signed in for this app session. A supplied API key takes precedence." :
                "Sign in for this app session or use an API key. Sign-in tokens stay in memory.";
        }
        panel.Children.Add(Ui.Row(signIn, signOut));
        panel.Children.Add(note);
        url.TextChanged += (_, _) => Refresh();
        Refresh();
        return panel;
    }

    private async Task<bool> SignInAsync(Sheet owner, NousPortal portal)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var sheet = new Sheet("Sign in to Nous Portal", null, 530, 405);
        sheet.Cancel.Content = "Cancel";
        var status = Ui.Label("Requesting a verification code…", "muted");
        sheet.Form.Children.Add(status);
        var dialog = sheet.OpenAsync(owner, sheet.Cancel, stop.Token);
        var login = portal.SignInAsync(value => Dispatcher.UIThread.Post(() =>
        {
            if (!sheet.IsVisible || stop.IsCancellationRequested) return;
            status.Text = $"Enter this code by {value.ExpiresAt.LocalDateTime:t} to allow model inference for this agent.";
            sheet.Form.Children.Add(new SelectableTextBlock { Text = value.UserCode, FontSize = 25, FontFamily = Ui.Font("MonoFont") });
            sheet.Form.Children.Add(new SelectableTextBlock { Text = value.VerificationUri.AbsoluteUri });
            sheet.Form.Children.Add(Ui.Row(Ui.Button("Copy code", async (_, _) => await Ui.CopyAsync(sheet, value.UserCode)),
                Ui.Button("Open verification page", async (_, _) =>
                {
                    try
                    {
                        if (!await Launcher.LaunchUriAsync(value.VerificationUri))
                            throw new InvalidOperationException("Open the address in your browser.");
                    }
                    catch (Exception ex) { sheet.Fail(ex); }
                }, "outline")));
            sheet.Form.Children.Add(Ui.Label("Only approve your own sign-in. Keep this code private.", "muted"));
        }), stop.Token);
        try
        {
            if (await Task.WhenAny(dialog, login) == dialog)
            {
                await stop.CancelAsync();
                try { await login; }
                catch (OperationCanceledException) { }
                finally { portal.SignOut(); }
                return false;
            }
            await login;
            return portal.IsSignedIn;
        }
        finally
        {
            if (sheet.IsVisible) sheet.Close();
            await dialog;
        }
    }
}

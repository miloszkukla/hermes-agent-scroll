using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Hermes.Application;
using Hermes.Desktop.Views;

namespace Hermes.Desktop;

public sealed partial class App : Avalonia.Application
{
    internal AgentHost? StartupHost { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ActualThemeVariantChanged += (_, _) => Skins.Paint(this, _appearance);
    }

    private Preferences _appearance = new();

    public static void SetAppearance(Appearance theme) => SetAppearance(new Preferences { Theme = theme });

    internal static void SetAppearance(Preferences settings)
    {
        if (Current is not App app) return;
        app._appearance = new Preferences
        {
            Theme = settings.Theme, Skin = settings.Skin, Accent = settings.Accent,
            ChatTextSize = settings.ChatTextSize, ChatFont = settings.ChatFont
        };
        app.RequestedThemeVariant = Skins.Find(settings.Skin).DarkOnly ? ThemeVariant.Dark : settings.Theme switch
        {
            Appearance.Dark => ThemeVariant.Dark,
            Appearance.Light => ThemeVariant.Light,
            _ => ThemeVariant.Default
        };
        Skins.Paint(app, app._appearance);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                var launch = DesktopLaunch.Parse(desktop.Args ?? []);
                var profile = new Profile(launch.Home, launch.ProfileName);
                var host = new AgentHost(profile);
                StartupHost = host;
                if (launch.Session != null && host.Store.Get(launch.Session) == null)
                    throw new ArgumentException("The selected conversation is unavailable in this profile.");
                SetAppearance(host.Settings);
                desktop.MainWindow = new MainWindow(host, launch, startPrivateClient: true);
                StartupHost = null;
            }
            catch (Exception ex)
            {
                StartupHost?.Dispose();
                StartupHost = null;
                desktop.MainWindow = new Window
                {
                    Title = "Hermes · Startup failed", Width = 540, Height = 260,
                    Content = new SelectableTextBlock
                    {
                        Margin = new Thickness(30), TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Text = $"Hermes could not open this profile.\n\n{ex.Message}"
                    }
                };
                Console.Error.WriteLine(ex);
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}

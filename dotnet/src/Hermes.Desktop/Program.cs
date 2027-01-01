using Avalonia;
#if DEBUG
using XamlMcp.Avalonia;
#endif

namespace Hermes.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine(Hermes.Application.DesktopLaunch.Help);
            return 0;
        }
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
#if DEBUG
        if (Environment.GetEnvironmentVariable("XAML_MCP") == "1") builder.AttachXamlMcp();
#endif
        return builder;
    }
}

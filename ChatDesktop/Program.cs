using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace ChatDesktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) =>
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}

/// <summary>Initializes the Avalonia theme and the desktop lifetime.</summary>
public sealed class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    internal static void ApplyTheme(string theme)
    {
        var application = Current ?? throw new InvalidOperationException("Application is not initialized.");
        application.RequestedThemeVariant = theme switch
        {
            "system" => ThemeVariant.Default,
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => throw new ArgumentException("Invalid theme.")
        };
    }

    internal static TextBlock CreateStatusText()
    {
        var text = new TextBlock { Name = "StatusText", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkRed };
        text.ActualThemeVariantChanged += (_, _) =>
            text.Foreground = text.ActualThemeVariant == ThemeVariant.Dark ? Brushes.LightCoral : Brushes.DarkRed;
        return text;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }
}

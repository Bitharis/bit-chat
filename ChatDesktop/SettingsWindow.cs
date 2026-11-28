using Avalonia;
using Avalonia.Controls;
using IntranetChat;

namespace ChatDesktop;

/// <summary>Edits the local listening and discovery settings.</summary>
public sealed class SettingsWindow : Window
{
    private readonly ChatState state;
    private readonly TextBox name = new();
    private readonly TextBox port = new();
    private readonly ComboBox mode = new() { ItemsSource = new[] { "Automatic (same subnet)", "Manual addresses", "Self-hosted discovery server" } };
    private readonly TextBox server = new() { PlaceholderText = "http://server:5080" };
    private readonly TextBlock status = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Avalonia.Media.Brushes.DarkRed };

    public SettingsWindow(ChatState state)
    {
        this.state = state;
        Title = "Settings";
        Width = 480;
        Height = 500;
        var settings = state.Snapshot().Settings;
        name.Text = settings.Name;
        port.Text = settings.Port.ToString();
        server.Text = settings.ServerUrl;
        mode.SelectedIndex = settings.DiscoveryMode switch { "automatic" => 0, "manual" => 1, "server" => 2, _ => -1 };
        var save = new Button { Content = "Save settings" };
        save.Click += async (_, _) =>
        {
            try
            {
                if (!int.TryParse(port.Text, out var value)) throw new ArgumentException("Enter a valid port.");
                var discovery = mode.SelectedIndex switch { 0 => "automatic", 1 => "manual", 2 => "server", _ => throw new ArgumentException("Select a discovery method.") };
                await state.SetSettings(new Settings(name.Text?.Trim() ?? "", value, discovery, server.Text?.Trim() ?? ""));
                Close();
            }
            catch (Exception ex) { status.Text = ex.Message; }
        };
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 8,
                Children =
                {
                    status, new TextBlock { Text = "Display name" }, name,
                    new TextBlock { Text = "Incoming port" }, port,
                    new TextBlock { Text = "A port change takes effect after restarting the application.", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new TextBlock { Text = "Discovery method" }, mode,
                    new TextBlock { Text = "Discovery server URL" }, server, save
                }
            }
        };
    }
}

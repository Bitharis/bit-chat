using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using ChatDesktop;
using IntranetChat;

namespace ChatTests;

public sealed class ThemeTests
{
    [Fact]
    public async Task SettingsApplyThemesAndRestartRestoresSelection()
    {
        var directory = Path.Combine(Path.GetTempPath(), "intranet-chat-theme-tests-" + Guid.NewGuid());
        var previousDirectory = Environment.GetEnvironmentVariable("CHAT_DATA_DIR");
        Directory.CreateDirectory(directory);
        try
        {
            await using var session = HeadlessUnitTestSession.StartNew(typeof(App));
            await session.Dispatch(async () =>
            {
                await using (var state = new ChatState(directory))
                {
                    var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    listener.Stop();
                    await state.SetSettings(state.Snapshot().Settings with { Name = "user", Port = port, DiscoveryMode = "manual" });

                    await SelectTheme(state, 2, ThemeVariant.Dark, "dark");
                    await SelectTheme(state, 1, ThemeVariant.Light, "light");
                    await SelectTheme(state, 0, ThemeVariant.Default, "system");
                    await SelectTheme(state, 2, ThemeVariant.Dark, "dark");
                }

                Environment.SetEnvironmentVariable("CHAT_DATA_DIR", directory);
                var main = new MainWindow();
                var closed = new TaskCompletionSource();
                main.Closed += (_, _) => closed.TrySetResult();
                main.Show();
                try
                {
                    Assert.Equal(ThemeVariant.Dark, Application.Current!.RequestedThemeVariant);
                    Assert.Equal(ThemeVariant.Dark, main.ActualThemeVariant);
                    var status = main.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "StatusText");
                    Assert.Equal(Brushes.LightCoral, status.Foreground);
                }
                finally
                {
                    main.Close();
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHAT_DATA_DIR", previousDirectory);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task SelectTheme(ChatState state, int index, ThemeVariant variant, string expected)
    {
        var window = new SettingsWindow(state);
        var closed = new TaskCompletionSource();
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        try
        {
            var selector = window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "ThemeSelector");
            var currentIndex = state.Snapshot().Settings.Theme switch { "system" => 0, "light" => 1, "dark" => 2, _ => -1 };
            Assert.Equal(currentIndex, selector.SelectedIndex);
            selector.SelectedIndex = index;
            var save = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Save settings"));
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(expected, state.Snapshot().Settings.Theme);
            Assert.Equal(variant, Application.Current!.RequestedThemeVariant);
        }
        finally { window.Close(); }
    }
}

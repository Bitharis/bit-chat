using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using IntranetChat;

namespace ChatDesktop;

/// <summary>Displays local identity, contacts, discovery, and conversations.</summary>
public sealed class MainWindow : Window
{
    private readonly TextBlock status = App.CreateStatusText();
    private readonly TextBlock identity = new() { TextWrapping = TextWrapping.Wrap, FontFamily = FontFamily.Parse("monospace") };
    private readonly ListBox contacts = new() { MaxHeight = 150 };
    private readonly ListBox discovered = new() { MaxHeight = 150 };
    private readonly TextBox contactName = new();
    private readonly TextBox contactHost = new();
    private readonly TextBox contactPort = new() { Text = ChatState.DefaultPort.ToString() };
    private readonly TextBox contactFingerprint = new();
    private readonly TextBlock conversation = new() { Text = "Select a contact", FontSize = 20 };
    private readonly StackPanel messages = new() { Spacing = 8 };
    private readonly ScrollViewer messageScroll;
    private readonly TextBox text = new() { AcceptsReturn = true, Height = 85, MaxLength = 10000, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock attachmentLabel = new();
    private readonly Button sendButton = new() { Content = "Send" };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private ChatState? state;
    private Contact? selected;
    private string? attachmentName;
    private string? attachmentData;
    private Message[] lastMessages = [];
    private bool shutdownComplete;
    private bool shuttingDown;

    public MainWindow()
    {
        Title = "Intranet Chat";
        Width = 1050;
        Height = 760;
        MinWidth = 750;
        MinHeight = 500;
        messageScroll = new ScrollViewer { Content = messages, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };

        var settingsButton = new Button { Content = "Settings", HorizontalAlignment = HorizontalAlignment.Right };
        settingsButton.Click += async (_, _) => await Run(async () =>
        {
            if (state is null) return;
            await new SettingsWindow(state).ShowDialog(this);
            Refresh();
        });
        var trustButton = new Button { Content = "Trust contact" };
        trustButton.Click += async (_, _) => await Run(TrustContact);
        var attachButton = new Button { Content = "Choose file" };
        attachButton.Click += async (_, _) => await Run(ChooseFile);
        var clearButton = new Button { Content = "Remove attachment" };
        clearButton.Click += (_, _) => ClearAttachment();
        sendButton.Click += async (_, _) => await Run(Send);
        contacts.SelectionChanged += (_, _) =>
        {
            if (contacts.SelectedItem is ContactItem item)
            {
                if (selected == item.Contact) return;
                selected = item.Contact;
                conversation.Text = selected.Name;
                lastMessages = [];
                RefreshHistory();
            }
        };
        discovered.SelectionChanged += (_, _) =>
        {
            if (discovered.SelectedItem is PeerItem item)
            {
                contactName.Text = item.Peer.Name;
                contactHost.Text = item.Peer.Host;
                contactPort.Text = item.Peer.Port.ToString();
                contactFingerprint.Text = item.Peer.Fingerprint;
                status.Text = "Compare this advertised fingerprint with your peer through a separate trusted channel before trusting it.";
            }
        };

        var sidebar = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Heading("Your identity"), new TextBlock { Text = "Share your fingerprint through a trusted channel.", TextWrapping = TextWrapping.Wrap },
                identity, Heading("Trusted contacts"), contacts, Heading("Discovered peers"),
                new TextBlock { Text = "Discovery is untrusted. Verify fingerprints separately.", TextWrapping = TextWrapping.Wrap },
                discovered, Heading("Add or update contact"),
                Label("Name", contactName), Label("IP address or hostname", contactHost),
                Label("Port", contactPort), Label("Verified fingerprint", contactFingerprint),
                trustButton,
                new TextBlock { Text = "Both people must verify and trust each other before exchanging messages.", TextWrapping = TextWrapping.Wrap }
            }
        };
        var compose = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "Message" }, text,
                new WrapPanel { Children = { attachButton, clearButton, sendButton } }, attachmentLabel
            }
        };
        var chat = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(16) };
        chat.Children.Add(conversation);
        Grid.SetRow(messageScroll, 1);
        chat.Children.Add(messageScroll);
        Grid.SetRow(compose, 2);
        chat.Children.Add(compose);

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("350,*") };
        body.Children.Add(new ScrollViewer { Content = sidebar, Margin = new Thickness(16) });
        Grid.SetColumn(chat, 1);
        body.Children.Add(chat);
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        root.Children.Add(settingsButton);
        Grid.SetRow(status, 1);
        root.Children.Add(status);
        Grid.SetRow(body, 2);
        root.Children.Add(body);
        Content = root;

        Opened += async (_, _) => await Run(Start);
        Closing += OnClosing;
        timer.Tick += (_, _) => Refresh();
    }

    private Task Start()
    {
        var directory = Environment.GetEnvironmentVariable("CHAT_DATA_DIR") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IntranetChat");
        state = new ChatState(directory);
        App.ApplyTheme(state.Snapshot().Settings.Theme);
        state.Error += message => Dispatcher.UIThread.Post(() => status.Text = message);
        state.Start();
        Refresh();
        timer.Start();
        return Task.CompletedTask;
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (shutdownComplete) return;
        e.Cancel = true;
        if (shuttingDown) return;
        shuttingDown = true;
        timer.Stop();
        try
        {
            if (state is not null) await state.DisposeAsync();
            shutdownComplete = true;
            Close();
        }
        catch (Exception ex)
        {
            shuttingDown = false;
            status.Text = $"Could not stop chat service: {ex.Message}";
        }
    }

    private async Task Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    private void Refresh()
    {
        if (state is null) return;
        var snapshot = state.Snapshot();
        identity.Text = snapshot.Fingerprint;
        var selectedFingerprint = selected?.Fingerprint;
        var updatedContact = snapshot.Contacts.FirstOrDefault(c => c.Fingerprint == selectedFingerprint);
        contacts.ItemsSource = snapshot.Contacts.Select(c => new ContactItem(c)).ToArray();
        if (updatedContact is not null)
        {
            selected = updatedContact;
            conversation.Text = selected.Name;
            contacts.SelectedItem = contacts.Items.Cast<ContactItem>().FirstOrDefault(c => c.Contact.Fingerprint == selectedFingerprint);
        }
        discovered.ItemsSource = state.Discovered().Select(p => new PeerItem(p)).ToArray();
        RefreshHistory();
    }

    private void RefreshHistory()
    {
        if (state is null || selected is null) return;
        var history = state.History(selected.Fingerprint);
        if (history.SequenceEqual(lastMessages)) return;
        lastMessages = history;
        messages.Children.Clear();
        foreach (var message in history)
        {
            var item = new StackPanel { Spacing = 4, Margin = new Thickness(0, 8) };
            item.Children.Add(new TextBlock { Text = $"{(message.Direction == "sent" ? "You" : selected.Name)} · {message.Time.LocalDateTime:g}", FontWeight = FontWeight.Bold });
            item.Children.Add(new TextBlock { Text = message.Text, TextWrapping = TextWrapping.Wrap });
            if (message.FileData is not null && message.FileName is not null)
            {
                var button = new Button { Content = $"Save {message.FileName}" };
                button.Click += async (_, _) => await Run(() => SaveFile(message));
                item.Children.Add(button);
            }
            messages.Children.Add(item);
        }
        messageScroll.ScrollToEnd();
    }

    private async Task TrustContact()
    {
        if (state is null) return;
        if (!int.TryParse(contactPort.Text, out var port)) throw new ArgumentException("Enter a valid port.");
        await state.SaveContact(new Contact(contactName.Text?.Trim() ?? "", contactHost.Text?.Trim() ?? "", port, contactFingerprint.Text?.Trim() ?? ""));
        contactName.Text = contactHost.Text = contactFingerprint.Text = "";
        contactPort.Text = ChatState.DefaultPort.ToString();
        status.Text = "Contact saved. Make sure your peer also trusts your fingerprint.";
        Refresh();
    }

    private async Task ChooseFile()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose a file", AllowMultiple = false });
        if (files.Count == 0) return;
        await using var input = await files[0].OpenReadAsync();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int count;
        while ((count = await input.ReadAsync(chunk)) != 0)
        {
            if (buffer.Length + count > ChatState.MaxFileBytes) throw new ArgumentException("Files may not exceed 5 MiB.");
            await buffer.WriteAsync(chunk.AsMemory(0, count));
        }
        attachmentName = files[0].Name;
        attachmentData = Convert.ToBase64String(buffer.ToArray());
        attachmentLabel.Text = attachmentName;
    }

    private void ClearAttachment()
    {
        attachmentName = attachmentData = null;
        attachmentLabel.Text = "";
    }

    private async Task Send()
    {
        if (state is null || selected is null) throw new ArgumentException("Select a trusted contact first.");
        sendButton.IsEnabled = false;
        try
        {
            await state.Send(new OutgoingMessage(selected.Fingerprint, text.Text ?? "", attachmentName, attachmentData));
            text.Text = "";
            ClearAttachment();
            status.Text = "";
            RefreshHistory();
        }
        finally { sendButton.IsEnabled = true; }
    }

    private async Task SaveFile(Message message)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Save received file", SuggestedFileName = message.FileName });
        if (file is null) return;
        await using var output = await file.OpenWriteAsync();
        await output.WriteAsync(Convert.FromBase64String(message.FileData!));
    }

    private static TextBlock Heading(string title) => new() { Text = title, FontSize = 18, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 10, 0, 0) };
    private static StackPanel Label(string label, Control control) => new() { Spacing = 3, Children = { new TextBlock { Text = label }, control } };
    private sealed record ContactItem(Contact Contact) { public override string ToString() => Contact.Name; }
    private sealed record PeerItem(Peer Peer) { public override string ToString() => $"{Peer.Name} ({Peer.Host}:{Peer.Port})"; }
}

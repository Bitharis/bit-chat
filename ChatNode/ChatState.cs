using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace IntranetChat;

/// <summary>Local display, listening port, discovery, and appearance settings.</summary>
public record Settings(string Name, int Port, string DiscoveryMode, string ServerUrl, string Theme = "system");
/// <summary>A peer whose certificate fingerprint has been verified separately.</summary>
public record Contact(string Name, string Host, int Port, string Fingerprint);
/// <summary>An untrusted discovery announcement; it does not establish identity.</summary>
public record Peer(string Name, string Host, int Port, string Fingerprint);
/// <summary>A locally stored message; attachment contents are base64 encoded when present.</summary>
public record Message(string Peer, string Direction, string Text, string? FileName, string? FileData, DateTimeOffset Time);
/// <summary>A message and optional attachment addressed to a trusted fingerprint.</summary>
public record OutgoingMessage(string Fingerprint, string Text, string? FileName, string? FileData);
/// <summary>A point-in-time view of local identity, settings, and contacts.</summary>
public record StateSnapshot(string Fingerprint, Settings Settings, Contact[] Contacts, int ActivePort);
record WireMessage(string Text, string? FileName, string? FileData);
record StoredData(Settings Settings, List<Contact> Contacts, List<Message> Messages, int SchemaVersion = 0);

/// <summary>Owns peer identity, local history, discovery, and authenticated message transport.</summary>
public sealed class ChatState : IAsyncDisposable
{
    const int DiscoveryPort = 24820;
    const int PreviousDefaultPort = 44821;
    /// <summary>Maximum unencoded attachment size supported by the wire protocol.</summary>
    public const int MaxFileBytes = 5 * 1024 * 1024;
    /// <summary>Default TCP port for peer connections.</summary>
    public const int DefaultPort = 24821;
    const int MaxFrameBytes = 8 * 1024 * 1024;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly string dataPath;
    readonly X509Certificate2 certificate;
    readonly SemaphoreSlim mutex = new(1, 1);
    readonly ConcurrentDictionary<string, (Peer Peer, DateTimeOffset Seen)> peers = new();
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(4) };
    readonly CancellationTokenSource shutdown = new();
    readonly ConcurrentDictionary<Task, byte> connections = new();
    readonly List<Task> backgroundTasks = [];
    TcpListener? listener;
    StoredData data;
    int activePort;
    /// <summary>SHA-256 fingerprint of the local certificate, for out-of-band verification.</summary>
    public string Fingerprint { get; }
    /// <summary>Reports failures from the background listener and discovery tasks.</summary>
    public event Action<string>? Error;

    /// <summary>Loads or creates the identity and local state in the supplied directory.</summary>
    public ChatState(string directory)
    {
        Directory.CreateDirectory(directory);
        dataPath = Path.Combine(directory, "data.json");
        var certPath = Path.Combine(directory, "identity.pfx");
        if (!File.Exists(certPath))
        {
            using var key = RSA.Create(3072);
            var request = new CertificateRequest("CN=Intranet Chat", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(10));
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var file = new FileStream(certPath, options);
            file.Write(generated.Export(X509ContentType.Pfx));
        }
        certificate = X509CertificateLoader.LoadPkcs12FromFile(certPath, null);
        Fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        data = File.Exists(dataPath)
            ? JsonSerializer.Deserialize<StoredData>(File.ReadAllText(dataPath), Json) ?? throw new InvalidDataException("Invalid stored data.")
            : new StoredData(new Settings(Environment.UserName, DefaultPort, "automatic", ""), [], [], 1);
        if (data.SchemaVersion < 1)
        {
            var migrated = data with
            {
                Settings = data.Settings.Port == PreviousDefaultPort ? data.Settings with { Port = DefaultPort } : data.Settings,
                Contacts = data.Contacts.Select(c => c.Port == PreviousDefaultPort ? c with { Port = DefaultPort } : c).ToList(),
                SchemaVersion = 1
            };
            File.WriteAllText(dataPath + ".tmp", JsonSerializer.Serialize(migrated, Json));
            CommitState(migrated);
        }
    }

    /// <summary>Starts the incoming connection listener and discovery tasks.</summary>
    public void Start()
    {
        if (listener is not null) throw new InvalidOperationException("Chat service has already started.");
        activePort = data.Settings.Port;
        listener = new TcpListener(IPAddress.Any, activePort);
        listener.Start();
        backgroundTasks.Add(AcceptLoop(listener));
        backgroundTasks.Add(DiscoveryLoop());
        backgroundTasks.Add(BroadcastListener());
    }

    /// <summary>Returns current settings, trusted contacts, and the active listening port.</summary>
    public StateSnapshot Snapshot() => new(Fingerprint, data.Settings, data.Contacts.ToArray(), activePort);
    /// <summary>Returns stored messages for a trusted peer fingerprint.</summary>
    public Message[] History(string fingerprint) => data.Messages.Where(m => m.Peer == NormalizeFingerprint(fingerprint)).ToArray();
    /// <summary>Returns recently seen, unverified discovery announcements.</summary>
    public Peer[] Discovered() => peers.Values.Where(p => p.Seen > DateTimeOffset.UtcNow.AddSeconds(-45))
        .Select(p => p.Peer).Where(p => p.Fingerprint != Fingerprint).ToArray();

    static string NormalizeFingerprint(string value) => (value ?? "").Replace(":", "").Replace(" ", "").ToUpperInvariant();
    static bool ValidFingerprint(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
    static void ValidatePort(int port) { if (port is < 1 or > 65535) throw new ArgumentException("Port must be between 1 and 65535."); }
    static void ValidateName(string name) { if (string.IsNullOrWhiteSpace(name) || name.Length > 80) throw new ArgumentException("Name must contain 1 to 80 characters."); }

    /// <summary>Saves settings; a changed listening port takes effect after restart.</summary>
    public async Task SetSettings(Settings settings)
    {
        ValidateName(settings.Name);
        ValidatePort(settings.Port);
        if (settings.DiscoveryMode is not ("automatic" or "manual" or "server"))
            throw new ArgumentException("Invalid discovery mode.");
        if (settings.Theme is not ("system" or "light" or "dark"))
            throw new ArgumentException("Invalid theme.");
        if (settings.DiscoveryMode == "server" &&
            (!Uri.TryCreate(settings.ServerUrl, UriKind.Absolute, out var uri) || uri.Scheme != "http"))
            throw new ArgumentException("Discovery server must be an http:// URL.");
        await mutex.WaitAsync();
        try
        {
            var otherSettingsChanged = data.Settings with { Theme = settings.Theme } != settings;
            await Persist(data with { Settings = settings });
            if (otherSettingsChanged) peers.Clear();
        }
        finally { mutex.Release(); }
    }

    /// <summary>Saves a contact after its fingerprint has been verified out of band.</summary>
    public async Task SaveContact(Contact contact)
    {
        ValidateName(contact.Name);
        ValidatePort(contact.Port);
        if (string.IsNullOrWhiteSpace(contact.Host) || contact.Host.Length > 253) throw new ArgumentException("Enter a valid host.");
        var fp = NormalizeFingerprint(contact.Fingerprint);
        if (!ValidFingerprint(fp) || fp == Fingerprint) throw new ArgumentException("Enter the peer's 64-character SHA-256 fingerprint.");
        await mutex.WaitAsync();
        try
        {
            var contacts = data.Contacts.Where(c => c.Fingerprint != fp).Append(contact with { Fingerprint = fp }).ToList();
            await Persist(data with { Contacts = contacts });
        }
        finally { mutex.Release(); }
    }

    async Task Persist(StoredData updated)
    {
        var temp = dataPath + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(updated, Json));
        CommitState(updated);
    }

    void CommitState(StoredData updated)
    {
        // Publish the in-memory snapshot only after its replacement is persisted.
        File.Move(dataPath + ".tmp", dataPath, true);
        data = updated;
    }

    async Task AddMessage(Message message)
    {
        await mutex.WaitAsync();
        try { await Persist(data with { Messages = [.. data.Messages, message] }); }
        finally { mutex.Release(); }
    }

    static void ValidateMessage(WireMessage message)
    {
        if (message.Text is null || message.Text.Length > 10000) throw new ArgumentException("Text must be at most 10,000 characters.");
        if (message.FileData is not null)
        {
            if (string.IsNullOrWhiteSpace(message.FileName) || message.FileName.Length > 255 ||
                message.FileName.Contains('/') || message.FileName.Contains('\\'))
                throw new ArgumentException("Invalid file name.");
            try { if (Convert.FromBase64String(message.FileData).Length > MaxFileBytes) throw new ArgumentException("Files may not exceed 5 MiB."); }
            catch (FormatException) { throw new ArgumentException("Invalid file data."); }
        }
        else if (string.IsNullOrWhiteSpace(message.Text)) throw new ArgumentException("Enter a message or choose a file.");
    }

    /// <summary>Sends to a pinned peer and records the message after acknowledgement.</summary>
    public async Task Send(OutgoingMessage message)
    {
        var fp = NormalizeFingerprint(message.Fingerprint);
        var contact = data.Contacts.FirstOrDefault(c => c.Fingerprint == fp) ?? throw new ArgumentException("Peer is not trusted.");
        var wire = new WireMessage(message.Text, message.FileName, message.FileData);
        ValidateMessage(wire);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var client = new TcpClient();
        await client.ConnectAsync(contact.Host, contact.Port, timeout.Token);
        using var tls = new SslStream(client.GetStream(), false, (_, cert, _, _) => CertFingerprint(cert) == fp);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = contact.Host,
            ClientCertificates = new X509CertificateCollection { certificate },
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }, timeout.Token);
        await WriteFrame(tls, JsonSerializer.SerializeToUtf8Bytes(wire, Json), timeout.Token);
        var reply = Encoding.UTF8.GetString(await ReadFrame(tls, timeout.Token));
        if (reply != "OK") throw new IOException("Peer rejected the message: " + reply);
        await AddMessage(new Message(fp, "sent", wire.Text, wire.FileName, wire.FileData, DateTimeOffset.UtcNow));
    }

    static string CertFingerprint(X509Certificate? cert) =>
        cert is null ? "" : Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));

    async Task AcceptLoop(TcpListener listener)
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(shutdown.Token);
                var task = HandleClient(client);
                connections.TryAdd(task, 0);
                _ = task.ContinueWith(completed =>
                {
                    if (completed.Exception is { } error)
                        Error?.Invoke($"Incoming connection failed: {error.GetBaseException().Message}");
                    connections.TryRemove(completed, out _);
                },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (SocketException e) { Error?.Invoke($"Incoming connections unavailable: {e.Message}"); }
    }

    async Task HandleClient(TcpClient client)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            string peer = "";
            try
            {
                using var tls = new SslStream(client.GetStream(), false, (_, cert, _, _) =>
                {
                    peer = CertFingerprint(cert);
                    return data.Contacts.Any(c => c.Fingerprint == peer);
                });
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, timeout.Token);
                var wire = JsonSerializer.Deserialize<WireMessage>(await ReadFrame(tls, timeout.Token), Json)
                    ?? throw new InvalidDataException("Invalid message.");
                ValidateMessage(wire);
                await AddMessage(new Message(peer, "received", wire.Text, wire.FileName, wire.FileData, DateTimeOffset.UtcNow));
                await WriteFrame(tls, Encoding.UTF8.GetBytes("OK"), timeout.Token);
            }
            catch (Exception e) when (e is IOException or SocketException or AuthenticationException or OperationCanceledException or JsonException or ArgumentException)
            { if (!shutdown.IsCancellationRequested) Error?.Invoke($"Incoming connection failed: {e.Message}"); }
        }
    }

    static async Task WriteFrame(Stream stream, byte[] payload, CancellationToken ct)
    {
        if (payload.Length > MaxFrameBytes) throw new IOException("Message is too large.");
        // Each TLS payload is prefixed by its four-byte network-order length.
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, payload.Length);
        await stream.WriteAsync(prefix, ct);
        await stream.WriteAsync(payload, ct);
        await stream.FlushAsync(ct);
    }
    static async Task<byte[]> ReadFrame(Stream stream, CancellationToken ct)
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, ct);
        int length = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (length is < 1 or > MaxFrameBytes) throw new IOException("Invalid message size.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct);
        return payload;
    }

    async Task DiscoveryLoop()
    {
        using var udp = new UdpClient { EnableBroadcast = true };
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                var settings = data.Settings;
                var advertisement = new Peer(settings.Name, "", activePort, Fingerprint);
                if (settings.DiscoveryMode == "automatic")
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(advertisement, Json);
                    await udp.SendAsync(bytes, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
                }
                else if (settings.DiscoveryMode == "server")
                {
                    var url = settings.ServerUrl.TrimEnd('/');
                    using var response = await http.PostAsJsonAsync(url + "/peers", advertisement, shutdown.Token);
                    response.EnsureSuccessStatusCode();
                    var found = await http.GetFromJsonAsync<Peer?[]>(url + "/peers", shutdown.Token) ?? [];
                    if (data.Settings == settings)
                        foreach (var peer in found)
                            if (peer is not null) AddPeer(peer);
                }
            }
            catch (Exception e) when (e is SocketException or HttpRequestException or TaskCanceledException or JsonException)
            { if (!shutdown.IsCancellationRequested) Error?.Invoke($"Discovery failed: {e.Message}"); }
            try { await Task.Delay(TimeSpan.FromSeconds(10), shutdown.Token); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
        }
    }

    async Task BroadcastListener()
    {
        try
        {
            using var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            while (true)
            {
                var result = await udp.ReceiveAsync(shutdown.Token);
                if (data.Settings.DiscoveryMode != "automatic" || result.Buffer.Length > 2048) continue;
                try
                {
                    var peer = JsonSerializer.Deserialize<Peer>(result.Buffer, Json);
                    if (peer is not null) AddPeer(peer with { Host = result.RemoteEndPoint.Address.ToString() });
                }
                catch (JsonException) { Error?.Invoke("Ignored invalid discovery announcement."); }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (SocketException e) { Error?.Invoke($"Automatic discovery unavailable: {e.Message}"); }
    }
    void AddPeer(Peer peer)
    {
        var fp = NormalizeFingerprint(peer.Fingerprint);
        if (ValidFingerprint(fp) && fp != Fingerprint && peer.Port is > 0 and <= 65535 &&
            !string.IsNullOrWhiteSpace(peer.Name) && peer.Name.Length <= 80 && !string.IsNullOrWhiteSpace(peer.Host))
            peers[fp] = (peer with { Fingerprint = fp }, DateTimeOffset.UtcNow);
    }

    /// <summary>Stops listeners and waits for active connections before releasing resources.</summary>
    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync();
        await Task.WhenAll(backgroundTasks);
        await Task.WhenAll(connections.Keys);
        listener?.Stop();
        certificate.Dispose();
        http.Dispose();
        mutex.Dispose();
        shutdown.Dispose();
    }
}

using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Security.Authentication;
using System.Text.Json;
using IntranetChat;

namespace ChatTests;

public sealed class ChatStateTests
{
    [Fact]
    public async Task LegacySettingsUseSystemThemeAndThemeIsPersisted()
    {
        var directory = Path.Combine(Path.GetTempPath(), "intranet-chat-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var data = new
            {
                Settings = new { Name = "user", Port = 23001, DiscoveryMode = "manual", ServerUrl = "" },
                Contacts = Array.Empty<Contact>(),
                Messages = Array.Empty<Message>(),
                SchemaVersion = 1
            };
            await File.WriteAllTextAsync(Path.Combine(directory, "data.json"), JsonSerializer.Serialize(data, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            await using (var state = new ChatState(directory))
            {
                var settings = state.Snapshot().Settings;
                Assert.Equal("system", settings.Theme);
                await state.SetSettings(settings with { Theme = "dark" });
                await Assert.ThrowsAsync<ArgumentException>(() => state.SetSettings(settings with { Theme = "invalid" }));
            }

            await using var reloaded = new ChatState(directory);
            Assert.Equal("dark", reloaded.Snapshot().Settings.Theme);
            Assert.Equal(23001, reloaded.Snapshot().Settings.Port);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(44821, 24821)]
    [InlineData(23001, 23001)]
    public async Task MigratesPreviousDefaultPortButPreservesCustomPorts(int oldPort, int expectedPort)
    {
        var directory = Path.Combine(Path.GetTempPath(), "intranet-chat-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var data = new
            {
                Settings = new Settings("user", oldPort, "manual", ""),
                Contacts = new[]
                {
                    new Contact("default", "example", 44821, new string('A', 64)),
                    new Contact("custom", "example", 23000, new string('B', 64))
                },
                Messages = Array.Empty<Message>()
            };
            await File.WriteAllTextAsync(Path.Combine(directory, "data.json"), JsonSerializer.Serialize(data, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            await using (var state = new ChatState(directory))
            {
                var snapshot = state.Snapshot();
                Assert.Equal(expectedPort, snapshot.Settings.Port);
                Assert.Equal(24821, snapshot.Contacts[0].Port);
                Assert.Equal(23000, snapshot.Contacts[1].Port);
            }

            using var persisted = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "data.json")));
            Assert.Equal(expectedPort, persisted.RootElement.GetProperty("settings").GetProperty("port").GetInt32());
            Assert.Equal(24821, persisted.RootElement.GetProperty("contacts")[0].GetProperty("port").GetInt32());

            await using var reloaded = new ChatState(directory);
            Assert.Equal(expectedPort, reloaded.Snapshot().Settings.Port);
            Assert.Equal(24821, reloaded.Snapshot().Contacts[0].Port);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task VerifiedPeersCanExchangeFilesAndRestoreHistory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "intranet-chat-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var firstDirectory = Path.Combine(directory, "first");
        var secondDirectory = Path.Combine(directory, "second");
        try
        {
            var firstPort = FreePort();
            var secondPort = FreePort();
            await using var first = new ChatState(firstDirectory);
            await first.SetSettings(new Settings("first", firstPort, "manual", ""));
            first.Start();
            string secondFingerprint;
            await using (var second = new ChatState(secondDirectory))
            {
                await second.SetSettings(new Settings("second", secondPort, "manual", ""));
                second.Start();
                secondFingerprint = second.Fingerprint;
                await first.SaveContact(new Contact("second", "127.0.0.1", secondPort, secondFingerprint));
                var outgoing = new OutgoingMessage(secondFingerprint, "hello", "file.txt", Convert.ToBase64String("file contents"u8));

                var untrustedError = await Record.ExceptionAsync(() => first.Send(outgoing));
                Assert.True(untrustedError is IOException or AuthenticationException, untrustedError?.ToString());
                Assert.Empty(first.History(secondFingerprint));

                await second.SaveContact(new Contact("first", "127.0.0.1", firstPort, first.Fingerprint));
                await first.Send(outgoing);
                var sent = Assert.Single(first.History(secondFingerprint));
                var received = Assert.Single(second.History(first.Fingerprint));
                Assert.Equal("sent", sent.Direction);
                Assert.Equal("received", received.Direction);
                Assert.Equal("hello", received.Text);
                Assert.Equal("file contents"u8.ToArray(), Convert.FromBase64String(received.FileData!));
            }

            await using var restarted = new ChatState(secondDirectory);
            Assert.Equal(secondFingerprint, restarted.Fingerprint);
            Assert.Equal("hello", Assert.Single(restarted.History(first.Fingerprint)).Text);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task RefusesEndpointWithDifferentFingerprint()
    {
        var directory = Path.Combine(Path.GetTempPath(), "intranet-chat-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            await using var sender = new ChatState(Path.Combine(directory, "sender"));
            await using var receiver = new ChatState(Path.Combine(directory, "receiver"));
            var port = FreePort();
            await receiver.SetSettings(new Settings("receiver", port, "manual", ""));
            receiver.Start();
            await receiver.SaveContact(new Contact("sender", "127.0.0.1", 1234, sender.Fingerprint));
            var wrongFingerprint = new string('A', 64);
            await sender.SaveContact(new Contact("wrong identity", "127.0.0.1", port, wrongFingerprint));
            var mismatchError = await Record.ExceptionAsync(() => sender.Send(new OutgoingMessage(wrongFingerprint, "hello", null, null)));
            Assert.True(mismatchError is IOException or AuthenticationException, mismatchError?.ToString());
            Assert.Empty(sender.History(wrongFingerprint));
            Assert.Empty(receiver.History(sender.Fingerprint));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task ServerReadinessRetriesTimedOutRequests()
    {
        using var handler = new TimeoutOnceHandler();
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(100) };

        await WaitForServer(http, "http://127.0.0.1", () => false);

        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task ServerDiscoveryFindsPeersWithoutEstablishingTrust()
    {
        var directory = Path.Combine(Path.GetTempPath(), "intranet-chat-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var port = FreePort();
        var url = $"http://127.0.0.1:{port}";
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var serverDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "DiscoveryServer", "bin", configuration, "net10.0", "DiscoveryServer.dll"));
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(serverDll);
        start.Environment["ASPNETCORE_URLS"] = url;
        using var server = Process.Start(start) ?? throw new InvalidOperationException("Could not start discovery server.");
        server.BeginOutputReadLine();
        server.BeginErrorReadLine();
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
            await WaitForServer(http, url, () => server.HasExited);
            await using var first = new ChatState(Path.Combine(directory, "first"));
            await using var second = new ChatState(Path.Combine(directory, "second"));
            await first.SetSettings(new Settings("first", FreePort(), "server", url));
            await second.SetSettings(new Settings("second", FreePort(), "server", url));
            first.Start();
            second.Start();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!first.Discovered().Any(p => p.Fingerprint == second.Fingerprint) && DateTime.UtcNow < deadline)
                await Task.Delay(100);
            var peer = Assert.Single(first.Discovered(), p => p.Fingerprint == second.Fingerprint);
            Assert.Equal("127.0.0.1", peer.Host);
            Assert.Empty(first.Snapshot().Contacts);
            await Assert.ThrowsAsync<ArgumentException>(() => first.Send(new OutgoingMessage(peer.Fingerprint, "hello", null, null)));
            await first.SetSettings(first.Snapshot().Settings with { Theme = "dark" });
            Assert.Contains(first.Discovered(), p => p.Fingerprint == second.Fingerprint);

            var invalid = await http.PostAsJsonAsync(url + "/peers", new Peer("bad", "fake", 1234, "invalid"));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        finally
        {
            if (!server.HasExited) server.Kill(entireProcessTree: true);
            await server.WaitForExitAsync();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task WaitForServer(HttpClient http, string url, Func<bool> hasExited)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            HttpResponseMessage response;
            try { response = await http.GetAsync(url + "/peers"); }
            catch (Exception e) when ((e is HttpRequestException or TaskCanceledException) &&
                                      elapsed.Elapsed < TimeSpan.FromSeconds(15) && !hasExited())
            {
                await Task.Delay(100);
                continue;
            }

            using (response) response.EnsureSuccessStatusCode();
            return;
        }
    }

    private sealed class TimeoutOnceHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (++RequestCount == 1) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

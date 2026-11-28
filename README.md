# Intranet Chat

A .NET 10 and Avalonia desktop chat prototype for Windows and Linux. Messages
and files travel directly between peers over mutually authenticated TLS. The
optional discovery server is not involved in message delivery.

## Run

Install the .NET 10 SDK and run:

```text
dotnet run --project ChatDesktop
```

Each user runs their own instance. In Settings, choose a display name and one
of these discovery methods:

- **Automatic:** UDP broadcast on port 24820, usually limited to the local subnet.
- **Manual:** enter a peer's IP address or hostname and incoming port.
- **Server:** use the URL of a self-hosted discovery server.

The default incoming TCP port is 24821. Allow the chosen TCP port and, for
automatic discovery, UDP port 24820 through the firewall. Changing the TCP
port requires restarting the desktop app. These defaults are outside the
typical Windows and Linux ephemeral port ranges; those ranges are configurable
on each machine.

On upgrade, saved settings and contacts using the previous default TCP port
44821 are migrated to 24821; other saved ports are unchanged. Update all peers
and their firewall rules: older versions use different discovery and chat ports.

To run the optional discovery server on an intranet host:

```text
dotnet run --project DiscoveryServer --no-launch-profile --urls http://0.0.0.0:5080
```

Enter `http://SERVER_ADDRESS:5080` in each client's Settings and allow TCP
port 5080 through the server's firewall. Discovery server registrations expire
when not refreshed. The discovery server uses unencrypted HTTP and is
unauthenticated: use it only on a trusted intranet.

## Connect securely

Each user shares the SHA-256 fingerprint shown under **Your identity** with
the other user through a separate trusted channel. Select a discovered peer or
enter their address manually, compare the displayed fingerprint with the one
they shared, and choose **Trust contact**. Both users must trust each other.
Discovery announcements are not proof of identity; TLS checks the trusted
fingerprint on every connection.

Select a trusted contact to send a message or attach a file of up to 5 MiB.
Both peers must be online. Received files remain in history until explicitly
saved. Message history and files are stored locally without encryption.
The private identity key is also stored locally without a password; protect
the operating-system account and back it up securely. Deleting the identity
file changes your fingerprint and requires peers to verify you again.

Data is stored under the current user's application-data directory in
`IntranetChat`. Set `CHAT_DATA_DIR` before starting the app to use another
directory.

## Verify

```text
dotnet build IntranetChat.slnx
dotnet test ChatTests
dotnet list IntranetChat.slnx package --vulnerable --include-transitive
```

This is an early prototype, not a security-audited product. It does not provide
offline delivery, group chat, encrypted local history, or message deletion.
# bit-chat

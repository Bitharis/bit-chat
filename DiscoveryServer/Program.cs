using System.Collections.Concurrent;
using IntranetChat;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var peers = new ConcurrentDictionary<string, (Peer Peer, DateTimeOffset Seen)>();

app.MapPost("/peers", (Peer peer, HttpContext context) =>
{
    // The advertised host comes from the connection, not the untrusted request body.
    var address = context.Connection.RemoteIpAddress;
    var ip = address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4().ToString() : address?.ToString();
    if (ip is null || string.IsNullOrWhiteSpace(peer.Name) || peer.Name.Length > 80 ||
        peer.Port is < 1 or > 65535 || peer.Fingerprint is null ||
        peer.Fingerprint.Length != 64 || !peer.Fingerprint.All(Uri.IsHexDigit))
        return Results.BadRequest("Invalid peer.");
    var fingerprint = peer.Fingerprint.ToUpperInvariant();
    peers[fingerprint] = (peer with { Host = ip, Fingerprint = fingerprint }, DateTimeOffset.UtcNow);
    return Results.Ok();
});
app.MapGet("/peers", () =>
{
    var cutoff = DateTimeOffset.UtcNow.AddSeconds(-45);
    foreach (var entry in peers)
        if (entry.Value.Seen < cutoff) peers.TryRemove(entry.Key, out _);
    return peers.Values.Select(p => p.Peer).ToArray();
});
app.Run();

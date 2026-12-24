using System.IO.Compression;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ConnectObserver;

/// <summary>A message the dealer pushed.</summary>
internal sealed record Push(string Uri, IReadOnlyDictionary<string, string> Headers, byte[] Payload);

/// <summary>The websocket Spotify pushes messages over. It is reopened for as long as the session lasts.</summary>
internal sealed class Dealer(bool tls, HostDirectory hosts, AccessToken accessToken, Log log)
{
    private const int MaxMessage = 32 << 20;
    private static readonly TimeSpan PingEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PongWithin = TimeSpan.FromSeconds(10);

    /// <summary>Never returns normally.</summary>
    public async Task RunAsync(Action<Push> receive, CancellationToken ct)
    {
        var backoff = new Backoff(TimeSpan.FromMilliseconds(500), TimeSpan.FromMinutes(1));
        string? refusedToken = null;
        while (true)
        {
            using var socket = new ClientWebSocket();
            try
            {
                var token = await accessToken.GetAsync(refusedToken, ct);
                refusedToken = null;
                await ConnectAsync(socket, token, ct);
                if (socket.HttpStatusCode == HttpStatusCode.Unauthorized)
                {
                    refusedToken = token;
                    throw new WebSocketException("the dealer refused the access token");
                }
                await ReadAsync(socket, receive, backoff, ct);
            }
            catch (Exception e) when (e.IsTransient(ct))
            {
                log.Warn("lost the dealer connection; reconnecting", e);
            }
            await backoff.WaitAsync(ct);
        }
    }

    private async Task ConnectAsync(ClientWebSocket socket, string token, CancellationToken ct)
    {
        var host = await hosts.NextAsync("dealer", ct);
        socket.Options.SetRequestHeader("User-Agent", $"{Identity.Name}/{Identity.Version}");
        socket.Options.KeepAliveInterval = TimeSpan.Zero; // it has pings of its own
        socket.Options.CollectHttpResponseDetails = true;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await socket.ConnectAsync(new Uri($"{(tls ? "wss" : "ws")}://{host}/?access_token={token}"), limit.Token);
        }
        catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Unauthorized)
        {
        }
    }

    private async Task ReadAsync(ClientWebSocket socket, Action<Push> receive, Backoff backoff, CancellationToken ct)
    {
        // Silence for longer than a ping takes to be answered ends the
        // connection, as does a ping that can't be sent.
        using var alive = CancellationTokenSource.CreateLinkedTokenSource(ct);
        alive.CancelAfter(PingEvery + PongWithin);
        using var sending = new SemaphoreSlim(1);
        var pinging = PingAsync();
        try
        {
            var buffer = new byte[64 << 10];
            using var message = new MemoryStream();
            while (true)
            {
                message.SetLength(0);
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer.AsMemory(), alive.Token);
                    if (part.MessageType == WebSocketMessageType.Close)
                    {
                        throw new WebSocketException($"the dealer closed the connection ({socket.CloseStatus})");
                    }
                    message.Write(buffer, 0, part.Count);
                    if (message.Length > MaxMessage)
                    {
                        throw new InvalidDataException("the dealer sent too long a message");
                    }
                }
                while (!part.EndOfMessage);
                alive.CancelAfter(PingEvery + PongWithin);
                backoff.Reset();
                try
                {
                    if (Handle(message.GetBuffer().AsMemory(0, (int)message.Length), receive) is { } reply)
                    {
                        await SendAsync(reply);
                    }
                }
                catch (Exception e) when (e is JsonException or FormatException or InvalidDataException or InvalidOperationException
                    or Google.Protobuf.InvalidProtocolBufferException)
                {
                    log.Warn("ignoring a dealer message", e);
                }
            }
        }
        finally
        {
            await alive.CancelAsync();
            await pinging;
        }

        async Task PingAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(PingEvery, alive.Token);
                    await SendAsync("""{"type":"ping"}""");
                }
            }
            catch (Exception e) when (e is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
            {
                await alive.CancelAsync();
            }
        }

        async Task SendAsync(string text)
        {
            await sending.WaitAsync(alive.Token);
            try
            {
                await socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, true, alive.Token);
            }
            finally
            {
                sending.Release();
            }
        }
    }

    /// <summary>Hands on a message, or returns the reply to a request.</summary>
    internal static string? Handle(ReadOnlyMemory<byte> json, Action<Push> receive)
    {
        using var message = JsonDocument.Parse(json);
        var root = message.RootElement;
        switch (Text(root, "type"))
        {
            case "message":
                var headers = root.TryGetProperty("headers", out var h) && h.ValueKind == JsonValueKind.Object
                    ? h.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String)
                        .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.OrdinalIgnoreCase)
                    : [];
                receive(new Push(Text(root, "uri"), headers, Payload(root, headers)));
                return null;
            case "request":
                // Someone wants this device to play. It never does.
                return JsonSerializer.Serialize(new { Type = "reply", Key = Text(root, "key"), Payload = new { Success = false } }, Json.Options);
            default:
                return null; // "pong"
        }

        static string Text(JsonElement of, string name) =>
            of.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    }

    private static byte[] Payload(JsonElement message, Dictionary<string, string> headers)
    {
        // Some messages carry plain JSON; the ones of interest here don't.
        if (!message.TryGetProperty("payloads", out var payloads) || payloads.ValueKind != JsonValueKind.Array ||
            payloads.GetArrayLength() == 0 || payloads[0].ValueKind != JsonValueKind.String)
        {
            return [];
        }
        var data = payloads[0].GetBytesFromBase64();
        if (headers.GetValueOrDefault("Transfer-Encoding") != "gzip")
        {
            return data;
        }
        using var unzipped = new MemoryStream();
        using (var gzip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress))
        {
            gzip.CopyTo(unzipped);
        }
        return unzipped.ToArray();
    }
}

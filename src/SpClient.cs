using System.Net;
using System.Text.Json;
using Google.Protobuf;
using Spotify.Connectstate;
using Spotify.Extendedmetadata;

namespace ConnectObserver;

/// <summary>An "spclient" host answered with an error status.</summary>
internal sealed class RefusedException(string what, HttpStatusCode status, TimeSpan? retryAfter = null) : Exception($"{what} answered {(int)status}")
{
    public HttpStatusCode Status => status;
    public TimeSpan? RetryAfter => retryAfter;
}

/// <summary>The HTTP API that Spotify's own clients use, on behalf of the signed-in account.</summary>
internal sealed class SpClient(HttpClient http, bool tls, HostDirectory hosts, ClientToken clientToken, AccessToken accessToken, string deviceId)
{
    /// <summary>How long a request that may be repeated is, while the service or the network fails.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private volatile string? _host;

    /// <param name="Path">With its query, if any</param>
    /// <param name="Repeatable">Whether it may be sent again when it is unclear if the service acted on it</param>
    private sealed record Call(HttpMethod Method, string Path, byte[]? Body = null, string ContentType = Protobuf.ContentType,
        string? ConnectionId = null, bool Repeatable = true);

    /// <summary>Announces this device, and returns the cluster it then belongs to.</summary>
    public async Task<Cluster> PutStateAsync(string connectionId, PutStateRequest state, CancellationToken ct) =>
        Cluster.Parser.ParseFrom(await SendAsync(
            new Call(HttpMethod.Put, $"/connect-state/v1/devices/{deviceId}", state.ToByteArray(), ConnectionId: connectionId), ct));

    /// <summary>Asks the service to move the account's playback to a device, paused or as it is.</summary>
    public Task TransferAsync(string connectionId, string toDevice, bool paused, CancellationToken ct) =>
        SendAsync(new Call(HttpMethod.Post, $"/connect-state/v1/connect/transfer/from/{deviceId}/to/{Uri.EscapeDataString(toDevice)}",
            JsonSerializer.SerializeToUtf8Bytes(new { TransferOptions = new { RestorePaused = paused ? "pause" : "restore" } }, Json.Options),
            "application/json", connectionId, Repeatable: false), ct);

    public async Task<BatchedExtensionResponse> MetadataAsync(BatchedEntityRequest request, CancellationToken ct) =>
        BatchedExtensionResponse.Parser.ParseFrom(await SendAsync(
            new Call(HttpMethod.Post, "/extended-metadata/v0/extended-metadata", request.ToByteArray()), ct));

    /// <summary>GETs what a path, or an hm:// URL as found in Spotify's answers, names.</summary>
    public Task<byte[]> GetAsync(string path, CancellationToken ct) =>
        SendAsync(new Call(HttpMethod.Get, path.StartsWith("hm://", StringComparison.Ordinal) ? path["hm:/".Length..] : path), ct);

    private async Task<byte[]> SendAsync(Call call, CancellationToken ct)
    {
        var what = $"{call.Method} {call.Path.Split('?')[0]}";
        var started = TimeProvider.System.GetTimestamp();
        var backoff = new Backoff(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(8));
        string? refusedToken = null;
        while (true)
        {
            var token = await accessToken.GetAsync(refusedToken, ct);
            var host = _host ??= await hosts.NextAsync("spclient", ct);
            using var request = new HttpRequestMessage(call.Method, $"{(tls ? "https" : "http")}://{host}{call.Path}");
            request.Headers.Authorization = new("Bearer", token);
            request.Headers.Add("Client-Token", await clientToken.GetAsync(ct));
            if (call.ConnectionId is not null)
            {
                request.Headers.Add("X-Spotify-Connection-Id", call.ConnectionId);
            }
            if (call.Body is not null)
            {
                request.Content = new ByteArrayContent(call.Body);
                request.Content.Headers.ContentType = new(call.ContentType);
            }
            try
            {
                using var response = await http.SendAsync(request, ct);
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadAsByteArrayAsync(ct);
                }
                if (response.StatusCode == HttpStatusCode.Unauthorized && refusedToken is null)
                {
                    refusedToken = token;
                    continue;
                }
                var later = response.Headers.RetryAfter is { } retry ? retry.Delta ?? retry.Date - DateTimeOffset.UtcNow
                    : response.StatusCode == HttpStatusCode.TooManyRequests ? TimeSpan.FromSeconds(10)
                    : (TimeSpan?)null;
                if (response.StatusCode < HttpStatusCode.InternalServerError || !WorthAnother())
                {
                    throw new RefusedException(what, response.StatusCode, later);
                }
            }
            catch (Exception e) when (e.IsTransient(ct) && WorthAnother())
            {
                _host = null; // the next one may be better
            }
            await backoff.WaitAsync(ct);
        }

        bool WorthAnother() => call.Repeatable && TimeProvider.System.GetElapsedTime(started) < Patience;
    }
}

using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Spotify.Connectstate;

namespace ConnectObserver;

/// <summary>The observer's HTTP API; README.md describes it. It has no access control, so it belongs on loopback.</summary>
internal static class Api
{
    private sealed record TransferRequest(string? DeviceId, bool Paused);

    public static WebApplication Create(Observer observer, string listen, Log log)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://" + listen);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(3));
        var app = builder.Build();
        app.UseWebSockets();

        app.MapGet("/status", () => observer.Session is { } s ? Ok(new { s.Username, s.DeviceId }) : Results.NoContent());
        app.MapGet("/auth/code", () => observer.PairingCode is { } code ? Ok(code) : Results.NoContent());
        app.MapGet("/connect/devices", () => observer.Session switch
        {
            null => Results.NoContent(),
            { Cluster: null } => Results.NotFound(),
            { Cluster: { } cluster } s => Ok(Devices(cluster, s.DeviceId)),
        });
        app.MapGet("/context/tracks", (string? uri) => observer.Session is not { } s
            ? Results.NoContent()
            : s.Listings.Get(uri ?? "") is { } listing ? Ok(listing) : Results.BadRequest());
        app.MapPost("/connect/transfer", async (HttpContext context) =>
        {
            TransferRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<TransferRequest>(context.Request.Body, Json.Options, context.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.BadRequest();
            }
            if (observer.Session is not { } s)
            {
                return Results.NoContent();
            }
            if (request?.DeviceId is not { Length: > 0 } device)
            {
                return Results.BadRequest();
            }
            if (s.Cluster?.Device.ContainsKey(device) != true)
            {
                return Results.NotFound();
            }
            try
            {
                await s.TransferAsync(device, request.Paused, context.RequestAborted);
                return Results.NoContent();
            }
            catch (Exception e) when (e is RefusedException or RejectedException or InvalidOperationException || e.IsTransient(context.RequestAborted))
            {
                log.Warn("the transfer failed", e);
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }
        });
        app.MapGet("/events", async (HttpContext context) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            await SendEventsAsync(observer, context, app.Lifetime.ApplicationStopping);
        });
        return app;
    }

    private static IResult Ok<T>(T answer) => Results.Json(answer, Json.Options);

    internal static object Devices(Cluster cluster, string self) => new
    {
        cluster.ActiveDeviceId,
        Devices = cluster.Device.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => new
        {
            Id = d.Key,
            d.Value.Name,
            Type = d.Value.DeviceType.ToString().ToLowerInvariant(),
            IsSelf = d.Key == self,
            IsActive = d.Key == cluster.ActiveDeviceId,
        }),
        NowPlaying = cluster.PlayerState is { Track.Uri.Length: > 0 } player
            ? new
            {
                TrackUri = player.Track.Uri,
                player.ContextUri,
                Playing = player.IsPlaying && !player.IsPaused,
                Paused = player.IsPaused,
            }
            : null,
    };

    /// <summary>Sends each new cluster until the client leaves.</summary>
    private static async Task SendEventsAsync(Observer observer, HttpContext context, CancellationToken stopping)
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(stopping, context.RequestAborted);
        // Only the newest matters to a client that can't keep up.
        var clusters = Channel.CreateBounded<Cluster>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        void Changed(Cluster cluster) => clusters.Writer.TryWrite(cluster);
        observer.ClusterChanged += Changed;
        try
        {
            var leaving = WaitForCloseAsync();
            await foreach (var cluster in clusters.Reader.ReadAllAsync(ending.Token))
            {
                if (observer.Session is { } session)
                {
                    var frame = JsonSerializer.SerializeToUtf8Bytes(new { Type = "cluster", Data = Devices(cluster, session.DeviceId) }, Json.Options);
                    await socket.SendAsync(frame, WebSocketMessageType.Text, true, ending.Token);
                }
            }
            await leaving;
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException)
        {
        }
        finally
        {
            observer.ClusterChanged -= Changed;
            socket.Abort();
        }

        async Task WaitForCloseAsync()
        {
            try
            {
                var buffer = new byte[256];
                while ((await socket.ReceiveAsync(buffer.AsMemory(), ending.Token)).MessageType != WebSocketMessageType.Close)
                {
                }
            }
            catch (Exception e) when (e is OperationCanceledException or WebSocketException)
            {
            }
            await ending.CancelAsync();
        }
    }
}

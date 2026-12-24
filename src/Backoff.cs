namespace ConnectObserver;

/// <summary>
/// Doubling pauses, up to a cap, each shortened by up to a fifth at random so
/// that clients coming back from one outage don't return in step.
/// </summary>
internal sealed class Backoff
{
    private readonly TimeSpan _first;
    private readonly TimeSpan _cap;
    private TimeSpan _next;

    public Backoff(TimeSpan first, TimeSpan cap) => (_first, _cap, _next) = (first, cap, first);

    public void Reset() => _next = _first;

    public Task WaitAsync(CancellationToken ct)
    {
        var pause = _next * (1 - Random.Shared.NextDouble() / 5);
        _next = _next * 2 < _cap ? _next * 2 : _cap;
        return Task.Delay(pause, ct);
    }
}

internal static class Failures
{
    /// <summary>Whether an exchange with Spotify failed in a way that trying again later may mend.</summary>
    public static bool IsTransient(this Exception e, CancellationToken ct) =>
        !ct.IsCancellationRequested &&
        e is HttpRequestException or IOException or System.Net.Sockets.SocketException or System.Net.WebSockets.WebSocketException
            or OperationCanceledException or InvalidDataException or Google.Protobuf.InvalidProtocolBufferException
            or System.Text.Json.JsonException;
}

/// <summary>Spotify refused the account's credentials: only a new pairing helps.</summary>
internal sealed class RejectedException(string message) : Exception(message);

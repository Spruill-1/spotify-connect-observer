using System.Text.Json;

namespace ConnectObserver;

/// <summary>
/// Spotify's directory of its nearest hosts. Each call names the next one, so
/// a caller whose host failed asks again; the list is renewed when it is used
/// up or an hour old.
/// </summary>
internal sealed class HostDirectory(Uri directory, HttpClient http)
{
    private sealed record Hosts(string[] Names, DateTimeOffset Until)
    {
        public int Used { get; set; }
    }

    private readonly Dictionary<string, Hosts> _known = [];
    private readonly SemaphoreSlim _gate = new(1);

    /// <param name="kind">accesspoint, dealer or spclient</param>
    /// <returns>host:port</returns>
    public async Task<string> NextAsync(string kind, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_known.TryGetValue(kind, out var hosts) || hosts.Used == hosts.Names.Length || hosts.Until < DateTimeOffset.UtcNow)
            {
                using var answer = JsonDocument.Parse(await http.GetByteArrayAsync(new Uri(directory, "?type=" + kind), ct));
                var names = answer.RootElement.TryGetProperty(kind, out var list) ? list.EnumerateArray().Select(n => n.GetString()!).ToArray() : [];
                if (names.Length == 0)
                {
                    throw new InvalidDataException($"Spotify's directory lists no {kind}");
                }
                _known[kind] = hosts = new Hosts(names, DateTimeOffset.UtcNow.AddHours(1));
            }
            return hosts.Names[hosts.Used++];
        }
        finally
        {
            _gate.Release();
        }
    }
}

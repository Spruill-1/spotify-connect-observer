using System.Net;

namespace ConnectObserver;

internal static class Http
{
    /// <summary>
    /// The client for every request to Spotify. It pings a connection that has
    /// gone quiet under a request: one whose network path went away would
    /// otherwise stay in the pool, and time out each request sent on it.
    /// </summary>
    public static HttpClient Create()
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            KeepAlivePingDelay = TimeSpan.FromSeconds(15),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        http.DefaultRequestHeaders.UserAgent.Add(new(Identity.Name, Identity.Version));
        return http;
    }
}

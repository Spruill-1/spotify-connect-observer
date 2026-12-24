using System.Reflection;
using System.Security.Cryptography;

namespace ConnectObserver;

/// <summary>Where Spotify is. Only tests change it.</summary>
internal sealed record Endpoints
{
    public Uri Directory { get; init; } = new("https://apresolve.spotify.com/");
    public Uri ClientToken { get; init; } = new("https://clienttoken.spotify.com/v1/clienttoken");
    public Uri Login { get; init; } = new("https://login5.spotify.com/v3/login");
    public Uri PairingCode { get; init; } = new("https://accounts.spotify.com/oauth2/device/authorize");
    public Uri PairingToken { get; init; } = new("https://accounts.spotify.com/api/token");

    /// <summary>Whether the hosts that the directory names are spoken to over TLS.</summary>
    public bool Tls { get; init; } = true;

    /// <summary>The key accesspoints sign their half of the key exchange with.</summary>
    public RSAParameters AccessPointKey { get; init; } = new()
    {
        Modulus = Convert.FromHexString(
            "ace0460bffc230aff46bfec3bfbf863da191c6cc336c93a14fb3b01612acac6af180e7f614d9429dbe2e346643e362d2" +
            "327a1a0d923baedd1402b18155056104d52c96a44c1ecc024ad4b20c001f17edc22fc43521c8f0cbaed2add72b0f9db3" +
            "c5321a2afe59f35a0dac68f1fa621efb2c8d0cb7392d9247e3d7351a6dbd24c2ae255b88ffab73298a0bcccd0c586731" +
            "89e8bd3480784a5fc96b899d956bfc86d74f33a6781796c9c32d0d32a5abcd0527e2f710a39613c42f99c027bfed049c" +
            "3c275804b6b219f9c12f02e94863eca1b642a09d4825f8b39dd0e86af9484da1c2ba863042ea9db3086c190e48b39d66" +
            "eb0006a25aeea11b13873cd719e655bd"),
        Exponent = [1, 0, 1],
    };
}

/// <summary>Who the observer says it is.</summary>
internal static class Identity
{
    /// <summary>The client id of Spotify's own desktop client, which Connect devices share.</summary>
    public const string ClientId = "65b708073fc0480ea92a077233ca87bd";

    /// <summary>The Spotify client version whose protocol this speaks.</summary>
    public const ulong SpotifyVersion = 127700358;

    public const string Name = "spotify-connect-observer";

    public static string Version { get; } =
        typeof(Identity).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
}

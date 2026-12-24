using System.Buffers.Binary;

namespace ConnectObserver;

/// <summary>Spotify URIs, and the 128-bit ids ("gids") they carry in base62.</summary>
internal static class SpotifyUri
{
    private const string Digits = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";

    /// <summary>The URI of a gid, or "" when it isn't one.</summary>
    public static string FromGid(string type, ReadOnlySpan<byte> gid)
    {
        if (gid.Length != 16)
        {
            return "";
        }
        var number = BinaryPrimitives.ReadUInt128BigEndian(gid);
        Span<char> id = stackalloc char[22];
        for (var i = id.Length - 1; i >= 0; i--)
        {
            (number, var digit) = UInt128.DivRem(number, 62);
            id[i] = Digits[(int)digit];
        }
        return $"spotify:{type}:{id}";
    }

    public static bool IsTrack(string uri) => uri.StartsWith("spotify:track:", StringComparison.Ordinal);

    public static bool IsEpisode(string uri) => uri.StartsWith("spotify:episode:", StringComparison.Ordinal);

    /// <summary>Whether it names one thing to play, with metadata of its own.</summary>
    public static bool IsItem(string uri) => IsTrack(uri) || IsEpisode(uri);

    /// <summary>
    /// What the items of a context are, "track" or "episode", or null for a URI
    /// that names no context. An item often arrives as a gid alone, which does
    /// not say what it identifies.
    /// </summary>
    public static string? ItemTypeOf(string contextUri)
    {
        var parts = contextUri.Split(':');
        if (parts.Length < 3 || parts[0] != "spotify")
        {
            return null;
        }
        // spotify:user:someone:playlist:ID and spotify:user:someone:collection
        var type = parts[1] == "user" && parts.Length >= 4 ? parts[3] : parts[1];
        return type switch
        {
            "episode" or "show" or "chapter" or "audiobook" => "episode",
            "collection" when contextUri.EndsWith(":collection:your-episodes", StringComparison.Ordinal) => "episode",
            "album" or "artist" or "playlist" or "track" or "station" or "dailymix" or "collection" or "top" or "trackset"
                or "list" or "concept" or "genre" or "radio" or "folder" => "track",
            _ => null,
        };
    }
}

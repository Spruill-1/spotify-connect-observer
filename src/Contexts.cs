using System.Text.Json;
using Spotify.Playlist4;

namespace ConnectObserver;

/// <summary>Lists what an album, playlist, artist, show and so on holds.</summary>
internal static class Contexts
{
    /// <summary>A generated context hands out pages forever.</summary>
    private const int MaxPages = 256;

    /// <summary>What Spotify's own client asks the playlist service for at a time.</summary>
    private const int PlaylistPage = 50;

    private const string PlaylistPrefix = "spotify:playlist:";

    private sealed record Context(bool Loading, IReadOnlyList<Page>? Pages);

    private sealed record Page(IReadOnlyList<Item>? Tracks, string? PageUrl, string? NextPageUrl);

    private sealed record Item(string? Uri, byte[]? Gid);

    /// <summary>The URIs of its tracks and episodes, in its own order, at most so many.</summary>
    public static async Task<IReadOnlyList<string>> ListAsync(SpClient api, string uri, int most, CancellationToken ct)
    {
        if (SpotifyUri.IsItem(uri))
        {
            return [uri];
        }
        // The context service leaves out the episodes of a playlist that mixes
        // them with tracks, so playlists come from the playlist service. What
        // that one won't give is left to the context service to answer.
        if (uri.StartsWith(PlaylistPrefix, StringComparison.Ordinal))
        {
            try
            {
                return await ListPlaylistAsync(api, uri[PlaylistPrefix.Length..], most, ct);
            }
            catch (RefusedException)
            {
            }
        }
        return await ListContextAsync(api, uri, most, ct);
    }

    private static async Task<IReadOnlyList<string>> ListPlaylistAsync(SpClient api, string id, int most, CancellationToken ct)
    {
        var found = new List<string>();
        for (var from = 0; ;)
        {
            var list = SelectedListContent.Parser.ParseFrom(await api.GetAsync($"/playlist/v2/playlist/{id}?from={from}&length={PlaylistPage}", ct));
            var items = list.Contents?.Items ?? [];
            found.AddRange(items.Select(i => i.Uri).Where(SpotifyUri.IsItem));
            from += items.Count;
            if (found.Count >= most || items.Count == 0 || !list.Contents!.Truncated)
            {
                return found.Count > most ? found[..most] : found;
            }
        }
    }

    private static async Task<IReadOnlyList<string>> ListContextAsync(SpClient api, string uri, int most, CancellationToken ct)
    {
        var type = SpotifyUri.ItemTypeOf(uri) ?? throw new InvalidDataException("not a context: " + uri);
        var context = Read<Context>(await api.GetAsync("/context-resolve/v1/" + uri, ct));
        if (context.Loading)
        {
            throw new InvalidDataException($"{uri} is still loading");
        }
        var pages = new Queue<Page>(context.Pages ?? []);
        var found = new List<string>();
        for (var fetched = 0; pages.TryDequeue(out var page) && found.Count < most && fetched < MaxPages;)
        {
            // A page may only name where it is.
            if (page.Tracks is not { Count: > 0 } && page.PageUrl is { Length: > 0 } here)
            {
                page = await FetchAsync(here);
            }
            foreach (var item in page.Tracks ?? [])
            {
                var itemUri = item.Uri is { Length: > 0 } named ? named : SpotifyUri.FromGid(type, item.Gid);
                if (SpotifyUri.IsItem(itemUri))
                {
                    found.Add(itemUri);
                }
            }
            if (pages.Count == 0 && page.NextPageUrl is { Length: > 0 } next)
            {
                pages.Enqueue(await FetchAsync(next));
            }

            async Task<Page> FetchAsync(string url)
            {
                fetched++;
                return Read<Page>(await api.GetAsync(url, ct));
            }
        }
        return found.Count > most ? found[..most] : found;
    }

    private static T Read<T>(byte[] json) => JsonSerializer.Deserialize<T>(json, Json.Options) ?? throw new JsonException("null");
}

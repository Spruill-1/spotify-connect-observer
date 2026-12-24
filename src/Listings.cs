using Google.Protobuf.Collections;
using Spotify.Extendedmetadata;
using Spotify.Metadata;

namespace ConnectObserver;

/// <summary>What is known of a track or an episode; the show stands for an episode's album and artist.</summary>
internal sealed record TrackInfo(string Uri, string Name, IReadOnlyList<string> ArtistNames, string AlbumName, string AlbumUri, string? AlbumCoverUrl,
    string ReleaseDate, int DiscNumber, int TrackNumber, int Duration);

/// <param name="Track">Null until its metadata has come in</param>
internal sealed record ListedTrack(string Uri, TrackInfo? Track);

/// <param name="Ready">Whether the list is complete, if perhaps not yet all metadata</param>
internal sealed record Listing(string Uri, bool Ready, IReadOnlyList<ListedTrack> Tracks);

/// <summary>
/// Lists contexts, and describes their tracks, in the background: an answer
/// says what is known so far, and asking again gets the rest. The requests are
/// batched and spaced out, so that a long playlist never looks like a flood.
/// </summary>
internal sealed class Listings(SpClient api, Log log, CancellationToken stopping)
{
    /// <summary>Spotify's own limit for a playlist, so that any is listed whole.</summary>
    private const int MaxTracks = 10_000;

    private const int Batch = 100;
    private static readonly TimeSpan BatchPause = TimeSpan.FromSeconds(1);

    /// <summary>How long a list is good for: a playlist may be edited.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);

    /// <summary>The least time between attempts at what failed or is missing.</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(2);

    private sealed class Entry
    {
        public IReadOnlyList<string>? Uris;
        public DateTimeOffset At;
        public bool Working;
        public DateTimeOffset NextWork;
    }

    private readonly Lock _lock = new();
    private readonly Recent<Entry> _entries = new(8);
    private readonly Recent<TrackInfo> _tracks = new(MaxTracks + 200);
    private readonly SemaphoreSlim _describing = new(1);

    /// <summary>What is known of a context so far, or null when the URI names none.</summary>
    public Listing? Get(string uri)
    {
        if (SpotifyUri.ItemTypeOf(uri) is null)
        {
            return null;
        }
        lock (_lock)
        {
            var entry = _entries.Get(uri) ?? _entries.Add(uri, new Entry());
            var now = DateTimeOffset.UtcNow;
            if (now - entry.At > Fresh)
            {
                entry.Uris = null;
            }
            List<ListedTrack> tracks = [.. (entry.Uris ?? []).Select(u => new ListedTrack(u, _tracks.Get(u)))];
            if (!entry.Working && now >= entry.NextWork && (entry.Uris is null || tracks.Exists(t => t.Track is null)))
            {
                entry.Working = true;
                _ = Task.Run(() => WorkAsync(uri, entry), stopping);
            }
            return new Listing(uri, entry.Uris is not null, tracks);
        }
    }

    private async Task WorkAsync(string uri, Entry entry)
    {
        try
        {
            var uris = entry.Uris;
            if (uris is null)
            {
                uris = await Contexts.ListAsync(api, uri, MaxTracks, stopping);
                lock (_lock)
                {
                    entry.Uris = uris;
                    entry.At = DateTimeOffset.UtcNow;
                }
            }
            await DescribeAsync(uris);
        }
        catch (Exception e)
        {
            if (!stopping.IsCancellationRequested)
            {
                log.Warn($"could not list {uri}", e);
            }
        }
        finally
        {
            lock (_lock)
            {
                entry.Working = false;
                entry.NextWork = DateTimeOffset.UtcNow + RetryAfter;
            }
        }
    }

    /// <summary>Fetches the metadata that is missing, one context at a time.</summary>
    private async Task DescribeAsync(IReadOnlyList<string> uris)
    {
        await _describing.WaitAsync(stopping);
        try
        {
            List<string> missing;
            lock (_lock)
            {
                missing = [.. uris.Distinct().Where(u => _tracks.Get(u) is null)];
            }
            var first = true;
            foreach (var batch in missing.Chunk(Batch))
            {
                if (!first)
                {
                    await Task.Delay(BatchPause, stopping);
                }
                first = false;
                var request = new BatchedEntityRequest();
                request.EntityRequest.AddRange(batch.Select(u => new EntityRequest
                {
                    EntityUri = u,
                    Query = { new ExtensionQuery { ExtensionKind = SpotifyUri.IsTrack(u) ? ExtensionKind.TrackV4 : ExtensionKind.EpisodeV4 } },
                }));
                var answer = await api.MetadataAsync(request, stopping);
                lock (_lock)
                {
                    foreach (var kind in answer.ExtendedMetadata)
                    {
                        foreach (var item in kind.ExtensionData.Where(d => d.Header?.StatusCode == 200 && d.ExtensionData is not null))
                        {
                            _tracks.Add(item.EntityUri, kind.ExtensionKind == ExtensionKind.TrackV4
                                ? Describe(item.EntityUri, Track.Parser.ParseFrom(item.ExtensionData.Value))
                                : Describe(item.EntityUri, Episode.Parser.ParseFrom(item.ExtensionData.Value)));
                        }
                    }
                }
            }
        }
        finally
        {
            _describing.Release();
        }
    }

    // Spotify may answer with another release of the same recording, where the
    // one asked for is not available. The URI stays the one asked for: it is
    // what the context, and whoever asks, know it by.
    internal static TrackInfo Describe(string uri, Track track) => new(uri, track.Name, [.. track.Artist.Select(a => a.Name)],
        track.Album?.Name ?? "", SpotifyUri.FromGid("album", (track.Album?.Gid ?? Google.Protobuf.ByteString.Empty).Span),
        Cover(track.Album?.Cover) ?? Cover(track.Album?.CoverGroup?.Image), Iso(track.Album?.Date), track.DiscNumber, track.Number, track.Duration);

    internal static TrackInfo Describe(string uri, Episode episode) => new(uri, episode.Name, episode.Show is { Name.Length: > 0 } show ? [show.Name] : [],
        episode.Show?.Name ?? "", SpotifyUri.FromGid("show", (episode.Show?.Gid ?? Google.Protobuf.ByteString.Empty).Span),
        Cover(episode.CoverImage?.Image), Iso(episode.PublishTime), 0, 0, episode.Duration);

    /// <summary>The image nearest to "large" (640 px), whose neighbours are 300 and 64 px and, rarely, a bigger one.</summary>
    private static string? Cover(RepeatedField<Image>? images) =>
        images?.MinBy(i => i.HasSize ? Math.Abs((int)i.Size - (int)Image.Types.Size.Large) : int.MaxValue) is { FileId.Length: > 0 } image
            ? "https://i.scdn.co/image/" + Convert.ToHexStringLower(image.FileId.Span)
            : null;

    /// <summary>2004-06-15, 2004-06 or 2004, as far as it is known.</summary>
    private static string Iso(Date? date) => date switch
    {
        null or { Year: 0 } => "",
        { Month: 0 } => $"{date.Year:0000}",
        { Day: 0 } => $"{date.Year:0000}-{date.Month:00}",
        _ => $"{date.Year:0000}-{date.Month:00}-{date.Day:00}",
    };
}

/// <summary>A map that forgets what was used longest ago. Not thread-safe.</summary>
internal sealed class Recent<T>(int capacity) where T : class
{
    private readonly Dictionary<string, LinkedListNode<(string Key, T Value)>> _byKey = [];
    private readonly LinkedList<(string Key, T Value)> _byUse = new();

    public T? Get(string key)
    {
        if (!_byKey.TryGetValue(key, out var node))
        {
            return null;
        }
        _byUse.Remove(node);
        _byUse.AddFirst(node);
        return node.Value.Value;
    }

    public T Add(string key, T value)
    {
        if (_byKey.Remove(key, out var old))
        {
            _byUse.Remove(old);
        }
        _byKey[key] = _byUse.AddFirst((key, value));
        if (_byUse.Count > capacity)
        {
            _byKey.Remove(_byUse.Last!.Value.Key);
            _byUse.RemoveLast();
        }
        return value;
    }
}

using Google.Protobuf;
using Spotify.Metadata;

namespace ConnectObserver.Tests;

public class PartsTests
{
    [Fact]
    public void Gids_become_URIs()
    {
        Assert.Equal("spotify:track:4uLU6hMCjMI75M1A2tKUQC",
            SpotifyUri.FromGid("track", Convert.FromHexString(Gid("4uLU6hMCjMI75M1A2tKUQC"))));
        Assert.Equal("spotify:album:0000000000000000000001", SpotifyUri.FromGid("album", FakeSpotify.Gid(1)));
        Assert.Equal("", SpotifyUri.FromGid("track", [1, 2]));
    }

    private static string Gid(string base62) => base62.Aggregate(UInt128.Zero, (n, c) =>
        n * 62 + (UInt128)"0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ".IndexOf(c)).ToString("x32");

    [Theory]
    [InlineData("spotify:album:x", "track")]
    [InlineData("spotify:playlist:x", "track")]
    [InlineData("spotify:show:x", "episode")]
    [InlineData("spotify:user:someone:playlist:x", "track")]
    [InlineData("spotify:user:someone:collection", "track")]
    [InlineData("spotify:user:someone:collection:your-episodes", "episode")]
    [InlineData("spotify:user:someone", null)]
    [InlineData("spotify:image:x", null)]
    [InlineData("https://open.spotify.com/album/x", null)]
    [InlineData("", null)]
    public void A_context_says_what_its_items_are(string uri, string? type) => Assert.Equal(type, SpotifyUri.ItemTypeOf(uri));

    [Fact]
    public void The_least_recently_used_is_forgotten()
    {
        var recent = new Recent<string>(2);
        recent.Add("a", "1");
        recent.Add("b", "2");
        recent.Get("a");
        recent.Add("c", "3");
        recent.Add("c", "4");
        Assert.Equal(("1", null, "4"), (recent.Get("a"), recent.Get("b"), recent.Get("c")));
    }

    [Fact]
    public void Tracks_with_little_metadata_are_described_as_far_as_it_goes()
    {
        var bare = Listings.Describe("spotify:track:x", new Track { Name = "Bare" });
        Assert.Equal(("Bare", "", "", null, "", 0), (bare.Name, bare.AlbumName, bare.AlbumUri, bare.AlbumCoverUrl, bare.ReleaseDate, bare.TrackNumber));
        var year = Listings.Describe("spotify:track:x", new Track { Album = new Album { Date = new Date { Year = 1999 } } });
        Assert.Equal("1999", year.ReleaseDate);
        var month = Listings.Describe("spotify:track:x", new Track { Album = new Album { Date = new Date { Year = 1999, Month = 3 } } });
        Assert.Equal("1999-03", month.ReleaseDate);
    }

    [Theory]
    [InlineData("{\"type\":\"pong\"}")]
    [InlineData("{\"type\":\"message\",\"uri\":\"hm://x\",\"payloads\":[{\"plain\":\"json\"}]}")]
    [InlineData("{\"type\":\"message\",\"uri\":\"hm://x\",\"headers\":{\"Count\":1}}")]
    public void Dealer_messages_of_other_shapes_are_harmless(string json) =>
        Assert.Null(Dealer.Handle(System.Text.Encoding.UTF8.GetBytes(json), p => Assert.Empty(p.Payload)));

    [Fact]
    public void State_is_kept_and_reads_go_librespots()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var id = new SavedState(dir).DeviceId;
        Assert.Matches("^[0-9a-f]{40}$", id);
        new SavedState(dir).Paired(new("someone", [1, 2]));
        var saved = new SavedState(dir);
        Assert.Equal((id, "someone"), (saved.DeviceId, saved.Account!.Username));
        Assert.Equal([1, 2], saved.Account.Data);
        var file = Path.Combine(dir, "state.json");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

        File.WriteAllText(file, """
            {"device_id":"0123456789012345678901234567890123456789","event_manager":null,
             "credentials":{"username":"someone","data":"AQIDAP8="},"last_volume":65535}
            """);
        saved = new SavedState(dir);
        Assert.Equal("0123456789012345678901234567890123456789", saved.DeviceId);
        Assert.Equal(FakeSpotify.Credentials, saved.Account!.Data);
        File.WriteAllText(file, """{"device_id":"0123456789012345678901234567890123456789","credentials":{"username":"","data":null}}""");
        Assert.Null(new SavedState(dir).Account);
        Directory.Delete(dir, true);
    }
}

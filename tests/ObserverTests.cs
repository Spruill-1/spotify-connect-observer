using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Spotify;
using Spotify.Connectstate;

namespace ConnectObserver.Tests;

/// <summary>The whole observer, between its HTTP API and a stand-in for Spotify.</summary>
public sealed class ObserverTests : IAsyncDisposable
{
    private readonly FakeSpotify _spotify = new();
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly StringWriter _log = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly HttpClient _toSpotify = Http.Create();
    private readonly HttpClient _client = new();
    private WebApplication? _api;
    private Task _running = Task.CompletedTask;
    private string _deviceId = "";

    private async Task StartAsync(bool paired = true)
    {
        var saved = new SavedState(_dir);
        if (paired)
        {
            saved.Paired(new(FakeSpotify.Username, FakeSpotify.Credentials));
        }
        _deviceId = saved.DeviceId;
        var log = new Log(_log);
        var observer = new Observer(_spotify.Endpoints, saved, "Box (monitor)", _toSpotify, log);
        _api = Api.Create(observer, "127.0.0.1:0", log);
        await _api.StartAsync();
        _client.BaseAddress = new Uri(_api.Urls.First());
        _running = observer.RunAsync(_stop.Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await _running; _stop.Token.ThrowIfCancellationRequested(); });
        if (_api is not null)
        {
            await _api.DisposeAsync();
        }
        await _spotify.DisposeAsync();
        Directory.Delete(_dir, true);
        var log = _log.ToString();
        foreach (var secret in new[] { "ABCD", "token-", "client-token", FakeSpotify.Username })
        {
            Assert.DoesNotContain(secret, log);
        }
    }

    private async Task<JsonElement?> GetAsync(string path)
    {
        using var response = await _client.GetAsync(path);
        return response.StatusCode == HttpStatusCode.OK ? await response.Content.ReadFromJsonAsync<JsonElement>() : null;
    }

    private static async Task<T> EventuallyAsync<T>(Func<Task<T?>> get, Func<T, bool>? good = null, int seconds = 10)
    {
        for (var until = DateTime.UtcNow.AddSeconds(seconds); ;)
        {
            if (await get() is { } value && good?.Invoke(value) != false)
            {
                return value;
            }
            Assert.True(DateTime.UtcNow < until, "nothing came of it in time");
            await Task.Delay(20);
        }
    }

    private Task<JsonElement> DevicesAsync(Func<JsonElement, bool>? good = null) =>
        EventuallyJsonAsync("/connect/devices", good);

    private async Task<JsonElement> EventuallyJsonAsync(string path, Func<JsonElement, bool>? good = null, int seconds = 10) =>
        (await EventuallyAsync(async () => await GetAsync(path) is { } j ? new Box(j) : null, b => good?.Invoke(b.Json) != false, seconds)).Json;

    private sealed record Box(JsonElement Json);

    private Task UntilAsync(Func<bool> done) => EventuallyAsync(() => Task.FromResult(done() ? "" : null));

    [Fact]
    public async Task Signs_in_with_stored_credentials_and_reports_the_cluster()
    {
        await StartAsync();
        var devices = await DevicesAsync();
        Assert.Equal(FakeSpotify.Username, (await GetAsync("/status"))!.Value.GetProperty("username").GetString());
        Assert.Equal(FakeSpotify.Phone, devices.GetProperty("active_device_id").GetString());
        Assert.Equal((true, false), (devices.GetProperty("now_playing").GetProperty("playing").GetBoolean(),
            devices.GetProperty("now_playing").GetProperty("paused").GetBoolean()));
        var listed = devices.GetProperty("devices").EnumerateArray().ToDictionary(d => d.GetProperty("id").GetString()!);
        Assert.Equal("smartphone", listed[FakeSpotify.Phone].GetProperty("type").GetString());
        Assert.True(listed[FakeSpotify.Phone].GetProperty("is_active").GetBoolean());
        Assert.True(listed[_deviceId].GetProperty("is_self").GetBoolean());
        Assert.False(listed[FakeSpotify.Speaker].GetProperty("is_self").GetBoolean());
        await UntilAsync(() => _spotify.Pongs == 1);
        Assert.Null(await GetAsync("/auth/code"));

        var login = Assert.Single(_spotify.Logins);
        Assert.Equal(_deviceId, login.SystemInfo.DeviceId);
        Assert.Equal(AuthenticationType.AuthenticationStoredSpotifyCredentials, login.LoginCredentials.Typ);
    }

    [Fact]
    public async Task Announces_itself_hidden_and_unable_to_play()
    {
        await StartAsync();
        await DevicesAsync();
        var put = Assert.Single(_spotify.SeenAt("/connect-state/v1/devices/" + _deviceId));
        Assert.Equal(FakeSpotify.ConnectionId, put.Headers["X-Spotify-Connection-Id"]);
        Assert.Equal("application/x-protobuf", put.Headers["Content-Type"]);
        var state = PutStateRequest.Parser.ParseFrom(put.Body);
        Assert.Equal((PutStateReason.NewDevice, false), (state.PutStateReason, state.IsActive));
        Assert.Equal((true, false, true), (state.Device.DeviceInfo.Capabilities.Hidden, state.Device.DeviceInfo.Capabilities.CanBePlayer,
            state.Device.DeviceInfo.Capabilities.IsObservable));
        Assert.Equal("Box (monitor)", state.Device.DeviceInfo.Name);
    }

    [Fact]
    public async Task Follows_cluster_updates_and_passes_them_on()
    {
        await StartAsync();
        await DevicesAsync();
        using var events = new ClientWebSocket();
        await events.ConnectAsync(new Uri(_client.BaseAddress!.ToString().Replace("http:", "ws:") + "events"), default);
        _spotify.ActiveDevice = FakeSpotify.Speaker;
        _spotify.Playing = false;
        await _spotify.PushClusterAsync();

        var buffer = new byte[8192];
        var part = await events.ReceiveAsync(buffer, new CancellationTokenSource(5000).Token);
        var pushed = JsonDocument.Parse(buffer.AsMemory(0, part.Count)).RootElement;
        Assert.Equal("cluster", pushed.GetProperty("type").GetString());
        var devices = (await GetAsync("/connect/devices"))!.Value;
        Assert.Equal(JsonSerializer.Serialize(devices), JsonSerializer.Serialize(pushed.GetProperty("data")));
        Assert.Equal(FakeSpotify.Speaker, devices.GetProperty("active_device_id").GetString());
        Assert.False(devices.GetProperty("now_playing").GetProperty("playing").GetBoolean());

        _spotify.ActiveDevice = "";
        await _spotify.PushClusterAsync();
        Assert.Equal(JsonValueKind.Null, (await DevicesAsync(d => d.GetProperty("active_device_id").GetString() == ""))
            .GetProperty("now_playing").ValueKind);
    }

    [Fact]
    public async Task Refuses_to_play()
    {
        await StartAsync();
        await DevicesAsync();
        await _spotify.SendToDealersAsync("""
            {"type":"request","message_ident":"hm://connect-state/v1/player/command","key":"k1","headers":{},"payload":{"compressed":"AAAA"}}
            """);
        await UntilAsync(() => !_spotify.FromDealerClient.IsEmpty);
        Assert.Equal("""{"type":"reply","key":"k1","payload":{"success":false}}""", _spotify.FromDealerClient.First());
    }

    [Fact]
    public async Task Moves_playback_between_devices()
    {
        await StartAsync();
        await DevicesAsync();
        Assert.Equal(HttpStatusCode.NoContent, await TransferAsync(new { device_id = FakeSpotify.Speaker, paused = true }));
        var sent = Assert.Single(_spotify.SeenAt("/connect-state/v1/connect/transfer/"));
        Assert.Equal(("POST", $"/connect-state/v1/connect/transfer/from/{_deviceId}/to/{FakeSpotify.Speaker}"), (sent.Method, sent.Path));
        Assert.Equal("""{"transfer_options":{"restore_paused":"pause"}}""", Encoding.UTF8.GetString(sent.Body));
        Assert.Equal(("application/json", FakeSpotify.ConnectionId), (sent.Headers["Content-Type"], sent.Headers["X-Spotify-Connection-Id"]));

        Assert.Equal(HttpStatusCode.NotFound, await TransferAsync(new { device_id = "elsewhere" }));
        Assert.Equal(HttpStatusCode.BadRequest, await TransferAsync(new { }));
        // It may have been acted on, so it isn't sent again.
        _spotify.Fail("/connect-state/v1/connect/transfer/", 503);
        Assert.Equal(HttpStatusCode.BadGateway, await TransferAsync(new { device_id = FakeSpotify.Speaker }));
        Assert.Equal(2, _spotify.SeenAt("/connect-state/v1/connect/transfer/").Count);
    }

    private async Task<HttpStatusCode> TransferAsync(object body)
    {
        using var response = await _client.PostAsJsonAsync("/connect/transfer", body);
        return response.StatusCode;
    }

    [Fact]
    public async Task Pairs_when_it_has_no_credentials()
    {
        await StartAsync(paired: false);
        var code = await EventuallyJsonAsync("/auth/code");
        Assert.Equal(("https://spotify.com/pair?code=ABCD", "ABCD"), (code.GetProperty("url").GetString(), code.GetProperty("code").GetString()));
        Assert.True(code.GetProperty("expires_at").GetDateTimeOffset() > DateTimeOffset.Now.AddMinutes(50));
        foreach (var path in new[] { "/status", "/connect/devices", "/context/tracks?uri=spotify:album:x" })
        {
            using var response = await _client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        await UntilAsync(() => _spotify.SeenAt("/api/token").Count > 0);
        _spotify.Approved = true;
        await DevicesAsync();
        Assert.Null(await GetAsync("/auth/code"));
        Assert.Equal(FakeSpotify.Credentials, new SavedState(_dir).Account!.Data);
        Assert.Equal(_deviceId, new SavedState(_dir).DeviceId);
    }

    [Fact]
    public async Task Offers_a_new_pairing_when_the_stored_credentials_are_refused()
    {
        _spotify.RejectStoredCredentials = true;
        await StartAsync();
        await EventuallyJsonAsync("/auth/code");
        Assert.NotNull(new SavedState(_dir).Account);
        _spotify.RejectStoredCredentials = false;
        _spotify.Approved = true;
        await DevicesAsync();
    }

    [Fact]
    public async Task Reconnects_to_the_dealer_and_announces_itself_again()
    {
        await StartAsync();
        await DevicesAsync();
        _spotify.RevokeToken();
        _spotify.DropDealers();
        await UntilAsync(() => _spotify.SeenAt("/connect-state/v1/devices/").Count == 2);
        _spotify.ActiveDevice = FakeSpotify.Speaker;
        await _spotify.PushClusterAsync();
        await DevicesAsync(d => d.GetProperty("active_device_id").GetString() == FakeSpotify.Speaker);
    }

    [Fact]
    public async Task Reconnects_to_the_accesspoint()
    {
        await StartAsync();
        await UntilAsync(() => _spotify.Pongs == 1);
        _spotify.DropConnections();
        await UntilAsync(() => _spotify.Pongs == 2);
        await DevicesAsync();
    }

    [Fact]
    public async Task Rides_out_failing_services()
    {
        _spotify.Fail("/v1/clienttoken", 503);
        _spotify.Fail("/v3/login", 503);
        _spotify.Fail("/connect-state/v1/devices/", 500, 401);
        await StartAsync();
        await DevicesAsync();
    }

    [Fact]
    public async Task Waits_as_long_as_it_is_told_to()
    {
        _spotify.Failing["/connect-state/v1/devices/"] = new([(429, "1")]);
        await StartAsync();
        await UntilAsync(() => _spotify.SeenAt("/connect-state/v1/devices/").Count == 1);
        using (var response = await _client.GetAsync("/connect/devices"))
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        await Task.Delay(500);
        Assert.Single(_spotify.SeenAt("/connect-state/v1/devices/"));
        await DevicesAsync();
    }

    private async Task<List<(string Uri, string? Name)>> TracksAsync(string uri, Func<JsonElement, bool>? good = null)
    {
        await DevicesAsync();
        var listing = await EventuallyJsonAsync("/context/tracks?uri=" + Uri.EscapeDataString(uri),
            good ?? (l => l.GetProperty("ready").GetBoolean() && l.GetProperty("tracks").EnumerateArray().All(HasTrack)));
        return [.. listing.GetProperty("tracks").EnumerateArray().Select(t => (t.GetProperty("uri").GetString()!,
            HasTrack(t) ? t.GetProperty("track").GetProperty("name").GetString() : null))];
    }

    private static bool HasTrack(JsonElement entry) => entry.GetProperty("track").ValueKind == JsonValueKind.Object;

    [Fact]
    public async Task Describes_a_track_by_itself()
    {
        var uri = _spotify.AddTrack(7);
        await StartAsync();
        Assert.Equal([(uri, "Track 7")], await TracksAsync(uri));
        var track = (await GetAsync("/context/tracks?uri=" + uri))!.Value.GetProperty("tracks")[0].GetProperty("track");
        Assert.Equal($$"""
            {"uri":"{{uri}}","name":"Track 7","artist_names":["First","Second"],"album_name":"An Album","album_uri":"spotify:album:00000000000000000002la","album_cover_url":"https://i.scdn.co/image/bb","release_date":"2004-06-15","disc_number":1,"track_number":7,"duration":7000}
            """, track.GetRawText());
        Assert.Empty(_spotify.SeenAt("/context-resolve/"));
    }

    [Fact]
    public async Task Lists_a_long_playlist_with_its_episodes()
    {
        List<string> items = [.. Enumerable.Range(1, 119).Select(_spotify.AddTrack), _spotify.AddEpisode(500)];
        _spotify.Playlists["mixed"] = ["spotify:local:a:b:c:1", .. items];
        await StartAsync();
        var tracks = await TracksAsync("spotify:playlist:mixed");
        Assert.Equal(items, tracks.Select(t => t.Uri));
        Assert.Equal(("Track 1", "Episode 500"), (tracks[0].Name, tracks[^1].Name));
        Assert.Equal(["from=0&length=50", "from=50&length=50", "from=100&length=50"],
            _spotify.SeenAt("/playlist/").Select(s => s.Path.Split('?')[1]));
        Assert.Equal(2, _spotify.SeenAt("/extended-metadata/").Count);
    }

    [Fact]
    public async Task Lists_an_album_through_its_pages()
    {
        List<string> items = [.. Enumerable.Range(1, 4).Select(_spotify.AddTrack)];
        _spotify.Json["/context-resolve/v1/spotify:album:x"] = $$$"""
            {"uri":"spotify:album:x","pages":[
              {"tracks":[{"uri":"{{{items[0]}}}","uid":"u"},{"gid":"{{{Convert.ToBase64String(FakeSpotify.Gid(2))}}}","metadata":{"a":"b"}}]},
              {"page_url":"hm://pages/two?x=1:2"}]}
            """;
        _spotify.Json["/pages/two?x=1:2"] = $$"""{"tracks":[{"uri":"{{items[2]}}"}],"next_page_url":"hm://pages/three"}""";
        _spotify.Json["/pages/three"] = $$"""{"tracks":[{"uri":"{{items[3]}}"}]}""";
        await StartAsync();
        Assert.Equal(items, (await TracksAsync("spotify:album:x")).Select(t => t.Uri));
    }

    [Fact]
    public async Task Leaves_a_playlist_it_may_not_see_to_the_context_service()
    {
        var uri = _spotify.AddTrack(1);
        _spotify.Json["/context-resolve/v1/spotify:playlist:private"] = $$"""{"pages":[{"tracks":[{"uri":"{{uri}}"}]}]}""";
        await StartAsync();
        Assert.Equal([(uri, "Track 1")], await TracksAsync("spotify:playlist:private"));
    }

    [Fact]
    public async Task A_track_without_metadata_stays_listed()
    {
        _spotify.Playlists["p"] = [_spotify.AddTrack(1), FakeSpotify.TrackUri(2)];
        await StartAsync();
        Assert.Equal([(FakeSpotify.TrackUri(1), "Track 1"), (FakeSpotify.TrackUri(2), null)],
            await TracksAsync("spotify:playlist:p", l => l.GetProperty("tracks").EnumerateArray().Any(HasTrack)));
    }

    [Fact]
    public async Task What_cannot_be_listed_is_never_ready()
    {
        await StartAsync();
        await DevicesAsync();
        await UntilAsync(() => _spotify.SeenAt("/context-resolve/v1/spotify:album:gone").Count > 0 ||
            _client.GetAsync("/context/tracks?uri=spotify:album:gone").Result is null);
        Assert.False((await GetAsync("/context/tracks?uri=spotify:album:gone"))!.Value.GetProperty("ready").GetBoolean());
        // Polling it is no flood of requests to Spotify.
        for (var i = 0; i < 20; i++)
        {
            await GetAsync("/context/tracks?uri=spotify:album:gone");
            await Task.Delay(20);
        }
        Assert.Single(_spotify.SeenAt("/context-resolve/v1/spotify:album:gone"));
        using var response = await _client.GetAsync("/context/tracks?uri=nonsense");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}

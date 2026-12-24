using Google.Protobuf;
using Spotify.Connectstate;
using Spotify.Connectstate.Devices;

namespace ConnectObserver;

/// <summary>What the HTTP API answers from.</summary>
internal interface ISession
{
    string Username { get; }
    string DeviceId { get; }

    /// <summary>The account's devices and what they do, or null until Spotify has said.</summary>
    Cluster? Cluster { get; }

    Listings Listings { get; }
    Task TransferAsync(string toDevice, bool paused, CancellationToken ct);
}

/// <summary>
/// Signs in, and stays signed in: a Connect device that no app lists and that
/// can't play, which is told about all the others.
/// </summary>
internal sealed class Observer(Endpoints endpoints, SavedState saved, string deviceName, HttpClient http, Log log)
{
    private readonly HostDirectory _hosts = new(endpoints.Directory, http);
    private readonly ClientToken _clientToken = new(endpoints.ClientToken, http, saved.DeviceId);

    public ISession? Session { get; private set; }
    public PairingCode? PairingCode { get; private set; }

    /// <summary>Raised with each new cluster.</summary>
    public event Action<Cluster>? ClusterChanged;

    public async Task RunAsync(CancellationToken ct)
    {
        var backoff = new Backoff(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        var refused = false;
        while (true)
        {
            try
            {
                await RunSessionAsync(saved.Account is { } account && !refused ? account : await PairAsync(ct), backoff, ct);
            }
            catch (RejectedException e)
            {
                // Offer a new pairing. The credentials stay until there are new
                // ones, and are tried again when nobody takes the offer.
                log.Warn("the stored sign-in no longer works; pair the observer again", e);
                refused = true;
                continue;
            }
            catch (Exception e) when (e is RefusedException || e.IsTransient(ct))
            {
                log.Warn("no session; trying again", e);
            }
            refused = false;
            await backoff.WaitAsync(ct);
        }
    }

    /// <summary>Has the user approve this device, and trades that for lasting credentials.</summary>
    private async Task<SavedState.Credentials> PairAsync(CancellationToken ct)
    {
        log.Info("waiting to be paired: GET /auth/code has the link");
        var token = await new Pairing(endpoints, http).RunAsync(code => PairingCode = code, ct);
        using var ap = await ConnectAsync(AccessPoint.Token(token), ct);
        var account = new SavedState.Credentials(ap.Welcome.CanonicalUsername, ap.Welcome.ReusableAuthCredentials.ToByteArray());
        saved.Paired(account);
        log.Info("paired");
        return account;
    }

    private async Task<AccessPoint> ConnectAsync(Spotify.LoginCredentials credentials, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await AccessPoint.ConnectAsync(await _hosts.NextAsync("accesspoint", ct), endpoints.AccessPointKey, saved.DeviceId, credentials, ct);
            }
            catch (Exception e) when (attempt < 6 && e.IsTransient(ct))
            {
                log.Warn("an accesspoint failed; trying the next", e);
                await Task.Delay(500, ct);
            }
        }
    }

    /// <summary>Never returns normally.</summary>
    private async Task RunSessionAsync(SavedState.Credentials account, Backoff backoff, CancellationToken ct)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ap = await ConnectAsync(AccessPoint.StoredCredentials(account.Username, account.Data), ct);
        try
        {
            var accessToken = new AccessToken(endpoints.Login, http, _clientToken, saved.DeviceId,
                new(ap.Welcome.CanonicalUsername, ap.Welcome.ReusableAuthCredentials.ToByteArray()));
            await accessToken.GetAsync(null, ct);
            var session = new SignedIn(this, ap.Welcome.CanonicalUsername,
                new SpClient(http, endpoints.Tls, _hosts, _clientToken, accessToken, saved.DeviceId), ending.Token);
            Session = session;
            backoff.Reset();
            log.Info("signed in");
            Task[] parts = [HoldAccessPointAsync(), new Dealer(endpoints.Tls, _hosts, accessToken, log).RunAsync(session.Receive, ending.Token)];
            var ended = await Task.WhenAny(parts);
            await ending.CancelAsync();
            await Task.WhenAll(parts).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            await ended;
        }
        finally
        {
            Session = null;
            await ending.CancelAsync();
            ap.Dispose();
        }

        async Task HoldAccessPointAsync()
        {
            while (true)
            {
                try
                {
                    await ap.HoldAsync(ending.Token);
                }
                catch (Exception e) when (e.IsTransient(ending.Token))
                {
                    log.Warn("lost the accesspoint connection; reconnecting", e);
                }
                ap.Dispose();
                ap = await ConnectAsync(AccessPoint.StoredCredentials(account.Username, account.Data), ending.Token);
            }
        }
    }

    private sealed class SignedIn : ISession
    {
        private readonly Observer _observer;
        private readonly SpClient _api;
        private readonly CancellationToken _ending;
        private volatile string? _connectionId;
        private volatile Cluster? _cluster;
        private CancellationTokenSource _announcing = new();

        public SignedIn(Observer observer, string username, SpClient api, CancellationToken ending)
        {
            _observer = observer;
            _api = api;
            _ending = ending;
            Username = username;
            Listings = new Listings(api, observer.Log, ending);
        }

        public string Username { get; }
        public string DeviceId => _observer.DeviceId;
        public Cluster? Cluster => _cluster;
        public Listings Listings { get; }

        public Task TransferAsync(string toDevice, bool paused, CancellationToken ct) =>
            _api.TransferAsync(_connectionId ?? throw new InvalidOperationException("no dealer connection"), toDevice, paused, ct);

        public void Receive(Push push)
        {
            if (push.Uri.StartsWith("hm://pusher/v1/connections/", StringComparison.Ordinal) &&
                push.Headers.GetValueOrDefault("Spotify-Connection-Id") is { Length: > 0 } id)
            {
                // Each connection to the dealer starts with this. Spotify only
                // pushes clusters to one that a device was announced on.
                _connectionId = id;
                _announcing.Cancel();
                _announcing = CancellationTokenSource.CreateLinkedTokenSource(_ending);
                _ = AnnounceAsync(id, _announcing.Token);
            }
            else if (push.Uri.StartsWith("hm://connect-state/v1/cluster", StringComparison.Ordinal))
            {
                Update(ClusterUpdate.Parser.ParseFrom(push.Payload).Cluster);
            }
        }

        private async Task AnnounceAsync(string connectionId, CancellationToken ct)
        {
            var backoff = new Backoff(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30));
            while (true)
            {
                try
                {
                    Update(await _api.PutStateAsync(connectionId, DeviceState.Create(_observer.DeviceId, _observer.DeviceName), ct));
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (RefusedException e) when (e.RetryAfter is { } later)
                {
                    _observer.Log.Warn("could not announce the observer", e);
                    await Task.Delay(later > TimeSpan.Zero ? later : TimeSpan.FromSeconds(10), ct).ContinueWith(_ => { }, TaskScheduler.Default);
                }
                catch (Exception e)
                {
                    _observer.Log.Warn("could not announce the observer", e);
                    await backoff.WaitAsync(ct).ContinueWith(_ => { }, TaskScheduler.Default);
                }
            }
        }

        private void Update(Cluster? cluster)
        {
            if (cluster is not null)
            {
                _cluster = cluster;
                _observer.ClusterChanged?.Invoke(cluster);
            }
        }
    }

    private Log Log => log;
    private string DeviceId => saved.DeviceId;
    private string DeviceName => deviceName;
}

/// <summary>What the observer tells Spotify about itself.</summary>
internal static class DeviceState
{
    /// <summary>
    /// A computer that is hidden from the apps' device lists and can't be a
    /// player. It has to be "observable" and take part otherwise, or it is not
    /// told about the other devices.
    /// </summary>
    public static PutStateRequest Create(string deviceId, string name) => new()
    {
        ClientSideTimestamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        MemberType = MemberType.ConnectState,
        PutStateReason = PutStateReason.NewDevice,
        IsActive = false,
        Device = new Device
        {
            DeviceInfo = new DeviceInfo
            {
                CanPlay = true,
                Volume = 65535,
                Name = name,
                DeviceId = deviceId,
                DeviceType = DeviceType.Computer,
                DeviceSoftwareVersion = $"{Identity.Name} {Identity.Version}",
                ClientId = Identity.ClientId,
                SpircVersion = "3.2.6",
                Brand = "spotify",
                Model = Identity.Name,
                License = "premium",
                MetadataMap = { ["tier1_port"] = "0" },
                Capabilities = new Capabilities
                {
                    CanBePlayer = false,
                    Hidden = true,
                    GaiaEqConnectId = true,
                    IsObservable = true,
                    VolumeSteps = 100,
                    SupportedTypes = { "audio/track", "audio/episode", "audio/media" },
                    CommandAcks = true,
                    SupportsPlaylistV2 = true,
                    IsControllable = true,
                    SupportsSetBackendMetadata = true,
                    SupportsTransferCommand = true,
                    SupportsCommandRequest = true,
                    SupportsGzipPushes = true,
                    SupportsSetOptionsCommand = true,
                    SupportsDj = true,
                    SupportsRemoteSleepTimer = true,
                },
            },
            PlayerState = new PlayerState
            {
                IsSystemInitiated = true,
                PlaybackSpeed = 1,
                PlayOrigin = new PlayOrigin(),
                Suppressions = new Suppressions(),
                Options = new ContextPlayerOptions(),
            },
        },
    };
}

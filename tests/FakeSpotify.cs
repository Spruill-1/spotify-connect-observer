using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Spotify;
using Spotify.Clienttoken.Http.V0;
using Spotify.Connectstate;
using Spotify.Connectstate.Devices;
using Spotify.Extendedmetadata;
using Spotify.Login5.V3;
using Spotify.Metadata;
using Spotify.Playlist4;

namespace ConnectObserver.Tests;

internal sealed record Seen(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body);

/// <summary>
/// As much of Spotify as the observer talks to: the directory, an accesspoint,
/// the token services, the dealer and the "spclient" API, for one account with
/// a phone and a speaker.
/// </summary>
internal sealed class FakeSpotify : IAsyncDisposable
{
    public const string Username = "someone";
    public const string Phone = "phone-id";
    public const string Speaker = "speaker-id";
    public const string ConnectionId = "connection-id-0123456789-0123456789-0123456789";
    public static readonly byte[] Credentials = [1, 2, 3, 0, 255];

    private readonly RSA _key = RSA.Create(2048);
    private readonly WebApplication _web;
    private readonly TcpListener _accessPoint;
    private readonly ConcurrentDictionary<WebSocket, SemaphoreSlim> _dealers = [];
    private readonly ConcurrentDictionary<TcpClient, bool> _connections = [];
    private readonly ConcurrentQueue<Seen> _seen = [];
    private int _tokens;

    /// <summary>What the accesspoint was given: the hello, and each login.</summary>
    public ConcurrentQueue<ClientHello> Hellos { get; } = [];
    public ConcurrentQueue<ClientResponseEncrypted> Logins { get; } = [];
    public ConcurrentQueue<string> FromDealerClient { get; } = [];
    public int Pongs;

    /// <summary>The next answers of paths that start with a prefix, ahead of the usual ones.</summary>
    public ConcurrentDictionary<string, ConcurrentQueue<(int Status, string? RetryAfter)>> Failing { get; } = [];

    public bool RejectStoredCredentials { get; set; }
    public bool Approved { get; set; }
    public string ActiveDevice { get; set; } = Phone;
    public bool Playing { get; set; } = true;
    public Dictionary<string, List<string>> Playlists { get; } = [];
    public Dictionary<string, string> Json { get; } = [];

    /// <summary>Tracks and episodes whose metadata is to be had.</summary>
    public Dictionary<string, IMessage> Items { get; } = [];

    public string Url { get; }
    public Endpoints Endpoints { get; }

    public FakeSpotify(int port = 0, int accessPointPort = 0)
    {
        _accessPoint = new TcpListener(IPAddress.Loopback, accessPointPort);
        _accessPoint.Start();
        _ = AcceptAsync();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        _web = builder.Build();
        _web.UseWebSockets();
        _web.Run(ServeAsync);
        _web.StartAsync().GetAwaiter().GetResult();
        Url = _web.Urls.First();
        Endpoints = new Endpoints
        {
            Directory = new(Url + "/"),
            ClientToken = new(Url + "/v1/clienttoken"),
            Login = new(Url + "/v3/login"),
            PairingCode = new(Url + "/oauth2/device/authorize"),
            PairingToken = new(Url + "/api/token"),
            Tls = false,
            AccessPointKey = _key.ExportParameters(false),
        };
    }

    public string PublicModulus => Convert.ToHexStringLower(_key.ExportParameters(false).Modulus!);

    public async ValueTask DisposeAsync()
    {
        _accessPoint.Stop();
        DropConnections();
        await _web.DisposeAsync();
        _key.Dispose();
    }

    public IReadOnlyList<Seen> SeenAt(string prefix) => [.. _seen.Where(s => s.Path.StartsWith(prefix, StringComparison.Ordinal))];

    public void Fail(string prefix, params int[] statuses) =>
        Failing[prefix] = new(statuses.Select(s => (s, (string?)null)));

    public static byte[] Gid(int n) => [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(n))];

    public static string TrackUri(int n) => SpotifyUri.FromGid("track", Gid(n));

    public static string EpisodeUri(int n) => SpotifyUri.FromGid("episode", Gid(n));

    public string AddTrack(int n)
    {
        Items[TrackUri(n)] = new Track
        {
            Gid = ByteString.CopyFrom(Gid(n)),
            Name = "Track " + n,
            Number = n,
            DiscNumber = 1,
            Duration = 1000 * n,
            Artist = { new Artist { Name = "First" }, new Artist { Name = "Second" } },
            Album = new Album
            {
                Gid = ByteString.CopyFrom(Gid(9000)),
                Name = "An Album",
                Date = new Date { Year = 2004, Month = 6, Day = 15 },
                CoverGroup = new ImageGroup
                {
                    Image =
                    {
                        new Image { FileId = ByteString.CopyFrom(0xaa), Size = Image.Types.Size.Small },
                        new Image { FileId = ByteString.CopyFrom(0xbb), Size = Image.Types.Size.Large },
                        new Image { FileId = ByteString.CopyFrom(0xcc), Size = Image.Types.Size.Default },
                    },
                },
            },
        };
        return TrackUri(n);
    }

    public string AddEpisode(int n)
    {
        Items[EpisodeUri(n)] = new Episode
        {
            Gid = ByteString.CopyFrom(Gid(n)),
            Name = "Episode " + n,
            Duration = 5000,
            Show = new Show { Gid = ByteString.CopyFrom(Gid(9001)), Name = "A Show" },
        };
        return EpisodeUri(n);
    }

    public Cluster Cluster()
    {
        var cluster = new Cluster
        {
            ActiveDeviceId = ActiveDevice,
            Device =
            {
                [Phone] = new DeviceInfo { Name = "Phone", DeviceId = Phone, DeviceType = DeviceType.Smartphone },
                [Speaker] = new DeviceInfo { Name = "Speaker", DeviceId = Speaker, DeviceType = DeviceType.Speaker },
            },
        };
        if (ActiveDevice != "")
        {
            cluster.PlayerState = new PlayerState
            {
                Track = new ProvidedTrack { Uri = TrackUri(1) },
                ContextUri = "spotify:album:x",
                IsPlaying = true,
                IsPaused = !Playing,
            };
        }
        // Spotify leaves a hidden device in its owner's own view.
        foreach (var put in SeenAt("/connect-state/v1/devices/").Where(s => s.Method == "PUT"))
        {
            var device = PutStateRequest.Parser.ParseFrom(put.Body).Device.DeviceInfo;
            cluster.Device[device.DeviceId] = device;
        }
        return cluster;
    }

    /// <summary>Tells every connected observer about the cluster.</summary>
    public Task PushClusterAsync() => PushAsync("hm://connect-state/v1/cluster",
        new ClusterUpdate { Cluster = Cluster(), UpdateReason = ClusterUpdateReason.DeviceStateChanged }.ToByteArray());

    public Task PushAsync(string uri, byte[] payload)
    {
        using var zipped = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(zipped, System.IO.Compression.CompressionLevel.Fastest))
        {
            gzip.Write(payload);
        }
        return SendToDealersAsync(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "message",
            ["method"] = "PUT",
            ["uri"] = uri,
            ["headers"] = new Dictionary<string, string> { ["Transfer-Encoding"] = "gzip", ["Content-Type"] = "application/octet-stream" },
            ["payloads"] = new[] { Convert.ToBase64String(zipped.ToArray()) },
        }));
    }

    public async Task SendToDealersAsync(string text)
    {
        foreach (var (socket, gate) in _dealers)
        {
            await SendAsync(socket, gate, text);
        }
    }

    private static async Task SendAsync(WebSocket socket, SemaphoreSlim gate, string text)
    {
        await gate.WaitAsync();
        await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, default);
        gate.Release();
    }

    public void DropDealers()
    {
        foreach (var socket in _dealers.Keys)
        {
            socket.Abort();
        }
    }

    public void DropConnections()
    {
        foreach (var connection in _connections.Keys)
        {
            connection.Dispose();
        }
    }

    // ---- HTTP

    private async Task ServeAsync(HttpContext context)
    {
        var request = context.Request;
        if (context.WebSockets.IsWebSocketRequest)
        {
            await ServeDealerAsync(context);
            return;
        }
        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body);
        var path = request.Path.Value!;
        _seen.Enqueue(new Seen(request.Method, path + request.QueryString, request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(),
            StringComparer.OrdinalIgnoreCase), body.ToArray()));
        foreach (var (prefix, statuses) in Failing)
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal) && statuses.TryDequeue(out var failure))
            {
                context.Response.StatusCode = failure.Status;
                if (failure.RetryAfter is not null)
                {
                    context.Response.Headers.RetryAfter = failure.RetryAfter;
                }
                return;
            }
        }
        switch (path)
        {
            case "/":
                var kind = request.Query["type"].ToString();
                var here = kind == "accesspoint" ? _accessPoint.LocalEndpoint.ToString()! : request.Host.Value!;
                // Asked for several at once, it answers for all of them.
                await context.Response.WriteAsync(JsonSerializer.Serialize(request.Query["type"].ToDictionary(k => k!, k =>
                    new[] { k == "accesspoint" ? _accessPoint.LocalEndpoint.ToString()! : here })));
                break;
            case "/v1/clienttoken":
                await AnswerAsync(new ClientTokenResponse
                {
                    ResponseType = ClientTokenResponseType.ResponseGrantedTokenResponse,
                    GrantedToken = new GrantedTokenResponse { Token = "client-token", RefreshAfterSeconds = 1000, ExpiresAfterSeconds = 2000 },
                });
                break;
            case "/v3/login":
                await AnswerAsync(LogIn(LoginRequest.Parser.ParseFrom(body.ToArray())));
                break;
            case "/oauth2/device/authorize":
                await context.Response.WriteAsync("""
                    {"device_code":"secret","user_code":"ABCD","verification_uri":"https://spotify.com/pair",
                     "verification_uri_complete":"https://spotify.com/pair?code=ABCD","expires_in":3600,"interval":1}
                    """);
                break;
            case "/api/token":
                context.Response.StatusCode = Approved ? 200 : 400;
                await context.Response.WriteAsync(Approved ? """{"access_token":"paired","token_type":"Bearer","expires_in":3600}"""
                    : """{"error":"authorization_pending"}""");
                break;
            case var _ when request.Headers.Authorization != $"Bearer token-{_tokens}" || request.Headers["Client-Token"] != "client-token":
                context.Response.StatusCode = 401;
                break;
            case var _ when path.StartsWith("/connect-state/v1/devices/", StringComparison.Ordinal):
                await AnswerAsync(Cluster());
                break;
            case var _ when path.StartsWith("/connect-state/v1/connect/transfer/", StringComparison.Ordinal):
                await context.Response.WriteAsync("""{"ack_id":"1"}""");
                break;
            case "/extended-metadata/v0/extended-metadata":
                await AnswerAsync(Describe(BatchedEntityRequest.Parser.ParseFrom(body.ToArray())));
                break;
            case var _ when path.StartsWith("/playlist/v2/playlist/", StringComparison.Ordinal) &&
                Playlists.TryGetValue(path.Split('/')[^1], out var items):
                var from = int.Parse(request.Query["from"]!);
                var page = items.Skip(from).Take(int.Parse(request.Query["length"]!)).ToList();
                await AnswerAsync(new SelectedListContent
                {
                    Contents = new ListItems
                    {
                        Pos = from,
                        Truncated = from + page.Count < items.Count,
                        Items = { page.Select(u => new Item { Uri = u, Attributes = new ItemAttributes() }) },
                    },
                });
                break;
            case var _ when Json.TryGetValue(path + request.QueryString, out var json):
                await context.Response.WriteAsync(json);
                break;
            default:
                context.Response.StatusCode = 404;
                break;
        }

        async Task AnswerAsync(IMessage message)
        {
            context.Response.ContentType = "application/x-protobuf";
            await context.Response.Body.WriteAsync(message.ToByteArray());
        }
    }

    /// <summary>Makes the token in use invalid.</summary>
    public void RevokeToken() => _tokens++;

    private LoginResponse LogIn(LoginRequest request)
    {
        var prefix = ByteString.CopyFromUtf8("prefix");
        if (request.ChallengeSolutions is null)
        {
            return new LoginResponse
            {
                LoginContext = ByteString.CopyFromUtf8("context"),
                Challenges = new Challenges { Challenges_ = { new Spotify.Login5.V3.Challenge { Hashcash = new HashcashChallenge { Prefix = prefix, Length = 10 } } } },
            };
        }
        var hash = SHA1.HashData([.. prefix, .. request.ChallengeSolutions.Solutions[0].Hashcash.Suffix]);
        if (Hashcash.TrailingZeros(hash) < 10 || request.LoginContext.ToStringUtf8() != "context" ||
            !request.StoredCredential.Data.Span.SequenceEqual(Credentials))
        {
            return new LoginResponse { Error = LoginError.InvalidCredentials };
        }
        return new LoginResponse
        {
            Ok = new LoginOk
            {
                Username = Username,
                AccessToken = $"token-{++_tokens}",
                AccessTokenExpiresIn = 3600,
                StoredCredential = request.StoredCredential.Data,
            },
        };
    }

    private BatchedExtensionResponse Describe(BatchedEntityRequest request)
    {
        var answer = new BatchedExtensionResponse();
        foreach (var kind in request.EntityRequest.GroupBy(e => e.Query[0].ExtensionKind))
        {
            answer.ExtendedMetadata.Add(new EntityExtensionDataArray
            {
                ExtensionKind = kind.Key,
                ExtensionData =
                {
                    kind.Select(e => new EntityExtensionData
                    {
                        EntityUri = e.EntityUri,
                        Header = new EntityExtensionDataHeader { StatusCode = Items.ContainsKey(e.EntityUri) ? 200 : 404 },
                        ExtensionData = Items.TryGetValue(e.EntityUri, out var item) ? Any.Pack(item) : null,
                    }),
                },
            });
        }
        return answer;
    }

    private async Task ServeDealerAsync(HttpContext context)
    {
        if (context.Request.Query["access_token"] != $"token-{_tokens}")
        {
            context.Response.StatusCode = 401;
            return;
        }
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var gate = new SemaphoreSlim(1);
        _dealers[socket] = gate;
        try
        {
            await SendAsync(socket, gate, $$$"""
                {"type":"message","method":"PUT","uri":"hm://pusher/v1/connections/x","headers":{"Spotify-Connection-Id":"{{{ConnectionId}}}"}}
                """);
            var buffer = new byte[4096];
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer, default);
                if (part.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }
                var text = Encoding.UTF8.GetString(buffer, 0, part.Count);
                FromDealerClient.Enqueue(text);
                if (text.Contains("\"ping\""))
                {
                    await SendAsync(socket, gate, """{"type":"pong"}""");
                }
            }
        }
        catch (WebSocketException)
        {
        }
        finally
        {
            _dealers.TryRemove(socket, out _);
        }
    }

    // ---- the accesspoint

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                _ = ServeAccessPointAsync(await _accessPoint.AcceptTcpClientAsync());
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task ServeAccessPointAsync(TcpClient connection)
    {
        using var _ = connection;
        _connections[connection] = true;
        try
        {
            await using var stream = connection.GetStream();
            var start = await ReadAsync(stream, 6);
            var hello = await ReadAsync(stream, BinaryPrimitives.ReadInt32BigEndian(start.AsSpan(2)) - 6);
            var parsed = ClientHello.Parser.ParseFrom(hello);
            Hellos.Enqueue(parsed);
            var dh = new DiffieHellman();
            var response = Frame(new APResponseMessage
            {
                Challenge = new APChallenge
                {
                    LoginCryptoChallenge = new LoginCryptoChallengeUnion
                    {
                        DiffieHellman = new LoginCryptoDiffieHellmanChallenge
                        {
                            Gs = ByteString.CopyFrom(dh.PublicKey),
                            ServerSignatureKey = 0,
                            GsSignature = ByteString.CopyFrom(_key.SignData(dh.PublicKey, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1)),
                        },
                    },
                    FingerprintChallenge = new FingerprintChallengeUnion(),
                    PowChallenge = new PoWChallengeUnion(),
                    CryptoChallenge = new CryptoChallengeUnion(),
                    ServerNonce = ByteString.CopyFrom(new byte[16]),
                },
            });
            await stream.WriteAsync(response);
            byte[] said = [.. start, .. hello, .. response];
            var secret = dh.SharedSecret(parsed.LoginCryptoHello.DiffieHellman.Gc.Span);
            byte[] keys = [.. Enumerable.Range(1, 5).SelectMany(i => HMACSHA1.HashData(secret, (byte[])[.. said, (byte)i]))];
            var answer = ClientResponsePlaintext.Parser.ParseFrom(
                await ReadAsync(stream, BinaryPrimitives.ReadInt32BigEndian(await ReadAsync(stream, 4)) - 4));
            if (!answer.LoginCryptoResponse.DiffieHellman.Hmac.Span.SequenceEqual(HMACSHA1.HashData(keys.AsSpan(0, 20), said)))
            {
                return;
            }
            var receive = new Shannon(keys.AsSpan(20, 32));
            var send = new Shannon(keys.AsSpan(52, 32));
            uint received = 0, sent = 0;

            var (type, payload) = await ReceiveAsync();
            Assert.Equal(0xab, type);
            var login = ClientResponseEncrypted.Parser.ParseFrom(payload);
            Logins.Enqueue(login);
            var credentials = login.LoginCredentials;
            var good = credentials.Typ switch
            {
                AuthenticationType.AuthenticationStoredSpotifyCredentials => !RejectStoredCredentials && credentials.Username == Username &&
                    credentials.AuthData.Span.SequenceEqual(Credentials),
                AuthenticationType.AuthenticationSpotifyToken => credentials.AuthData.ToStringUtf8() == "paired",
                _ => false,
            };
            if (!good)
            {
                await SendPacketAsync(0xad, new APLoginFailed { ErrorCode = ErrorCode.BadCredentials }.ToByteArray());
                return;
            }
            await SendPacketAsync(0xac, new APWelcome
            {
                CanonicalUsername = Username,
                AccountTypeLoggedIn = AccountType.Spotify,
                CredentialsTypeLoggedIn = AccountType.Spotify,
                ReusableAuthCredentialsType = AuthenticationType.AuthenticationStoredSpotifyCredentials,
                ReusableAuthCredentials = ByteString.CopyFrom(Credentials),
            }.ToByteArray());
            await SendPacketAsync(0x1b, "US"u8.ToArray());
            await SendPacketAsync(0x50, """
                <?xml version="1.0"?><products><product><type>premium</type><image-url>https://i.scdn.co/image/{file_id}</image-url></product></products>
                """u8.ToArray());
            await SendPacketAsync(0x04, [1, 2, 3, 4, 5]);
            while (true)
            {
                (type, payload) = await ReceiveAsync();
                if (type == 0x49 && payload is [1, 2, 3, 4, 5])
                {
                    Interlocked.Increment(ref Pongs);
                    await SendPacketAsync(0x4a, []);
                }
            }

            async Task<(byte, byte[])> ReceiveAsync()
            {
                receive.Nonce(received++);
                var header = await ReadAsync(stream, 3);
                receive.Decrypt(header);
                var data = await ReadAsync(stream, BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1)));
                receive.Decrypt(data);
                var mac = new byte[4];
                receive.Finish(mac);
                Assert.Equal(mac, await ReadAsync(stream, 4));
                return (header[0], data);
            }

            async Task SendPacketAsync(byte packet, byte[] data)
            {
                byte[] all = [packet, (byte)(data.Length >> 8), (byte)data.Length, .. data];
                send.Nonce(sent++);
                send.Encrypt(all);
                var mac = new byte[4];
                send.Finish(mac);
                await stream.WriteAsync((byte[])[.. all, .. mac]);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
        finally
        {
            _connections.TryRemove(connection, out var _);
        }
    }

    private static byte[] Frame(IMessage message)
    {
        var body = message.ToByteArray();
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, frame.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int count)
    {
        var data = new byte[count];
        await stream.ReadExactlyAsync(data);
        return data;
    }
}

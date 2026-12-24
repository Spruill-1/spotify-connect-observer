using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Google.Protobuf;
using Spotify;

namespace ConnectObserver;

/// <summary>
/// An encrypted connection to a Spotify accesspoint. It turns a pairing into
/// lasting credentials, and it is held open for as long as the session lasts,
/// as every Spotify client does.
/// </summary>
internal sealed class AccessPoint : IDisposable
{
    private enum Packet : byte
    {
        Ping = 0x04,
        Pong = 0x49,
        Login = 0xab,
        Welcome = 0xac,
        LoginFailed = 0xad,
    }

    private const int MacLength = 4;
    private static readonly TimeSpan HandshakeLimit = TimeSpan.FromSeconds(30);

    /// <summary>The accesspoint pings every two minutes, so a longer silence means that it is gone.</summary>
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromMinutes(4);

    private readonly TcpClient _tcp = new() { NoDelay = true };
    private Stream _stream = Stream.Null;
    private Shannon _send = null!;
    private Shannon _receive = null!;
    private uint _sent;
    private uint _received;

    private AccessPoint()
    {
    }

    public APWelcome Welcome { get; private set; } = null!;

    public void Dispose() => _tcp.Dispose();

    public static LoginCredentials StoredCredentials(string username, ReadOnlySpan<byte> data) => new()
    {
        Typ = AuthenticationType.AuthenticationStoredSpotifyCredentials,
        Username = username,
        AuthData = ByteString.CopyFrom(data),
    };

    /// <summary>An OAuth access token. It names its account itself.</summary>
    public static LoginCredentials Token(string token) => new()
    {
        Typ = AuthenticationType.AuthenticationSpotifyToken,
        AuthData = ByteString.CopyFromUtf8(token),
    };

    /// <summary>Connects and logs in. Throws <see cref="RejectedException"/> when the credentials are no good.</summary>
    /// <param name="address">host:port</param>
    public static async Task<AccessPoint> ConnectAsync(string address, RSAParameters serverKey, string deviceId, LoginCredentials credentials,
        CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(HandshakeLimit);
        var ap = new AccessPoint();
        try
        {
            var colon = address.LastIndexOf(':');
            await ap._tcp.ConnectAsync(address[..colon], int.Parse(address.AsSpan(colon + 1)), limit.Token);
            ap._stream = ap._tcp.GetStream();
            await ap.ExchangeKeysAsync(serverKey, limit.Token);
            await ap.LogInAsync(deviceId, credentials, limit.Token);
            return ap;
        }
        catch
        {
            ap.Dispose();
            throw;
        }
    }

    private async Task ExchangeKeysAsync(RSAParameters serverKey, CancellationToken ct)
    {
        var dh = new DiffieHellman();
        var hello = Frame([0, 4], new ClientHello
        {
            BuildInfo = new BuildInfo
            {
                Product = Product.Client,
                ProductFlags = { ProductFlags.ProductFlagNone },
                Platform = Arm ? Platform.LinuxArm : Platform.LinuxX8664,
                Version = Identity.SpotifyVersion,
            },
            CryptosuitesSupported = { Cryptosuite.Shannon },
            ClientNonce = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(16)),
            Padding = ByteString.CopyFrom(0x1e),
            LoginCryptoHello = new LoginCryptoHelloUnion
            {
                DiffieHellman = new LoginCryptoDiffieHellmanHello { Gc = ByteString.CopyFrom(dh.PublicKey), ServerKeysKnown = 1 },
            },
        });
        await _stream.WriteAsync(hello, ct);

        var length = await ReadAsync(4, ct);
        var body = await ReadAsync(BodyLength(length, 64 << 10), ct);
        var answer = APResponseMessage.Parser.ParseFrom(body);
        if (answer.LoginFailed is { } failed)
        {
            throw Failure(failed);
        }
        var challenge = answer.Challenge?.LoginCryptoChallenge?.DiffieHellman ?? throw new InvalidDataException("the accesspoint sent no key");
        using (var rsa = RSA.Create(serverKey))
        {
            if (!rsa.VerifyData(challenge.Gs.Span, challenge.GsSignature.Span, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1))
            {
                throw new InvalidDataException("the accesspoint's key is not signed by Spotify");
            }
        }

        // The keys come from the shared secret and everything said so far.
        var secret = dh.SharedSecret(challenge.Gs.Span);
        byte[] said = [.. hello, .. length, .. body];
        var keys = new byte[5 * SHA1.HashSizeInBytes];
        for (var i = 0; i < 5; i++)
        {
            HMACSHA1.HashData(secret, [.. said, (byte)(i + 1)], keys.AsSpan(i * SHA1.HashSizeInBytes));
        }
        await _stream.WriteAsync(Frame([], new ClientResponsePlaintext
        {
            PowResponse = new PoWResponseUnion(),
            CryptoResponse = new CryptoResponseUnion(),
            LoginCryptoResponse = new LoginCryptoResponseUnion
            {
                DiffieHellman = new LoginCryptoDiffieHellmanResponse { Hmac = ByteString.CopyFrom(HMACSHA1.HashData(keys.AsSpan(0, 20), said)) },
            },
        }), ct);
        _send = new Shannon(keys.AsSpan(20, 32));
        _receive = new Shannon(keys.AsSpan(52, 32));
    }

    private static bool Arm => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    private async Task LogInAsync(string deviceId, LoginCredentials credentials, CancellationToken ct)
    {
        await SendAsync(Packet.Login, new ClientResponseEncrypted
        {
            LoginCredentials = credentials,
            VersionString = $"{Identity.Name} {Identity.Version}",
            SystemInfo = new SystemInfo
            {
                Os = Os.Linux,
                CpuFamily = Arm ? CpuFamily.CpuArm : CpuFamily.CpuX8664,
                SystemInformationString = $"{Identity.Name} {Identity.Version}; .NET {Environment.Version}",
                DeviceId = deviceId,
            },
        }.ToByteArray(), ct);

        // An accesspoint that didn't like the key exchange says so in the
        // clear: a short message, whose length can't be the start of a packet.
        var start = await ReadAsync(4, ct);
        if (BinaryPrimitives.ReadUInt32BigEndian(start) is > 4 and < 256)
        {
            var answer = APResponseMessage.Parser.ParseFrom(await ReadAsync(BodyLength(start, 256), ct));
            throw answer.LoginFailed is { } early ? Failure(early) : new InvalidDataException("the accesspoint ended the login");
        }
        var (packet, payload) = await ReceiveAsync(start, ct);
        Welcome = packet switch
        {
            Packet.Welcome => APWelcome.Parser.ParseFrom(payload),
            Packet.LoginFailed => throw Failure(APLoginFailed.Parser.ParseFrom(payload)),
            _ => throw new InvalidDataException($"the accesspoint answered the login with packet {(byte)packet:x2}"),
        };
    }

    private static Exception Failure(APLoginFailed failed)
    {
        var why = $"the accesspoint refused the login: {failed.ErrorCode}";
        return failed.ErrorCode is ErrorCode.BadCredentials or ErrorCode.CouldNotValidateCredentials
            ? new RejectedException(why)
            : new InvalidDataException(why);
    }

    /// <summary>Answers its pings until the connection ends, which is always an exception.</summary>
    public async Task HoldAsync(CancellationToken ct)
    {
        while (true)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(SilenceLimit);
            var (packet, payload) = await ReceiveAsync(await ReadAsync(3, limit.Token), limit.Token);
            if (packet == Packet.Ping)
            {
                await SendAsync(Packet.Pong, payload, limit.Token);
            }
        }
    }

    private static byte[] Frame(ReadOnlySpan<byte> prefix, IMessage message)
    {
        var frame = new byte[prefix.Length + 4 + message.CalculateSize()];
        prefix.CopyTo(frame);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(prefix.Length), (uint)frame.Length);
        message.WriteTo(frame.AsSpan(prefix.Length + 4));
        return frame;
    }

    private static int BodyLength(byte[] length, uint most)
    {
        var total = BinaryPrimitives.ReadUInt32BigEndian(length);
        return total is >= 4 && total <= most ? (int)total - 4 : throw new InvalidDataException($"the accesspoint announced {total} bytes");
    }

    private async Task SendAsync(Packet type, byte[] payload, CancellationToken ct)
    {
        var packet = new byte[3 + payload.Length + MacLength];
        packet[0] = (byte)type;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1), checked((ushort)payload.Length));
        payload.CopyTo(packet, 3);
        _send.Nonce(_sent++);
        _send.Encrypt(packet.AsSpan(..^MacLength));
        _send.Finish(packet.AsSpan(^MacLength..));
        await _stream.WriteAsync(packet, ct);
    }

    /// <param name="start">What was read of it so far: its three-byte header, and perhaps a byte more</param>
    private async Task<(Packet Type, byte[] Payload)> ReceiveAsync(byte[] start, CancellationToken ct)
    {
        _receive.Nonce(_received++);
        _receive.Decrypt(start.AsSpan(0, 3));
        var length = BinaryPrimitives.ReadUInt16BigEndian(start.AsSpan(1));
        var rest = await ReadAsync(length + MacLength - (start.Length - 3), ct);
        rest = [.. start.AsSpan(3), .. rest];
        _receive.Decrypt(rest.AsSpan(0, length));
        var mac = new byte[MacLength];
        _receive.Finish(mac);
        return mac.AsSpan().SequenceEqual(rest.AsSpan(length))
            ? ((Packet)start[0], rest[..length])
            : throw new InvalidDataException("a packet from the accesspoint is damaged");
    }

    private async Task<byte[]> ReadAsync(int count, CancellationToken ct)
    {
        var data = new byte[count];
        await _stream.ReadExactlyAsync(data, ct);
        return data;
    }
}

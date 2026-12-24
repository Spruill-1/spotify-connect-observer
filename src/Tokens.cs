using System.Diagnostics;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Spotify.Clienttoken.Data.V0;
using Spotify.Clienttoken.Http.V0;
using Spotify.Login5.V3;
using Spotify.Login5.V3.Credentials;

namespace ConnectObserver;

internal static class Protobuf
{
    public const string ContentType = "application/x-protobuf";

    /// <summary>POSTs a message and reads another. Any status but 200 is an <see cref="HttpRequestException"/>.</summary>
    public static async Task<T> PostAsync<T>(HttpClient http, Uri uri, IMessage message, MessageParser<T> parser, string? clientToken,
        CancellationToken ct) where T : IMessage<T>
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(message.ToByteArray()) };
        request.Content.Headers.ContentType = new(ContentType);
        request.Headers.Accept.Add(new(ContentType));
        if (clientToken is not null)
        {
            request.Headers.Add("Client-Token", clientToken);
        }
        using var response = await http.SendAsync(request, ct);
        return response.StatusCode == HttpStatusCode.OK
            ? parser.ParseFrom(await response.Content.ReadAsByteArrayAsync(ct))
            : throw new HttpRequestException($"{uri.Host} answered {(int)response.StatusCode}", null, response.StatusCode);
    }
}

/// <summary>The token that identifies the client program, whoever is signed in.</summary>
internal sealed class ClientToken(Uri uri, HttpClient http, string deviceId)
{
    private readonly SemaphoreSlim _gate = new(1);
    private string _token = "";
    private DateTimeOffset _until;

    public async Task<string> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_until < DateTimeOffset.UtcNow)
            {
                var answer = await Protobuf.PostAsync(http, uri, new ClientTokenRequest
                {
                    RequestType = ClientTokenRequestType.RequestClientDataRequest,
                    ClientData = new ClientDataRequest
                    {
                        ClientId = Identity.ClientId,
                        ClientVersion = "0.0.0",
                        ConnectivitySdkData = new ConnectivitySdkData
                        {
                            DeviceId = deviceId,
                            PlatformSpecificData = new PlatformSpecificData { DesktopLinux = new NativeDesktopLinuxData() },
                        },
                    },
                }, ClientTokenResponse.Parser, null, ct);
                var granted = answer.GrantedToken ?? throw new InvalidDataException($"no client token: {answer.ResponseType}");
                _token = granted.Token;
                _until = DateTimeOffset.UtcNow.AddSeconds(granted.RefreshAfterSeconds > 0 ? granted.RefreshAfterSeconds : 24 * 3600);
            }
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>The account's access token, renewed as it runs out ("login5").</summary>
internal sealed class AccessToken(Uri uri, HttpClient http, ClientToken clientToken, string deviceId, SavedState.Credentials account)
{
    private readonly SemaphoreSlim _gate = new(1);
    private SavedState.Credentials _account = account;
    private string _token = "";
    private DateTimeOffset _until;

    /// <summary>
    /// The token. Throws <see cref="RejectedException"/> when the account's
    /// credentials are no longer good.
    /// </summary>
    /// <param name="refused">A token that was just refused: anything but this one will do</param>
    public async Task<string> GetAsync(string? refused, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token == refused || _until < DateTimeOffset.UtcNow)
            {
                var ok = await LogInAsync(ct);
                _token = ok.AccessToken;
                _until = DateTimeOffset.UtcNow.AddSeconds(ok.AccessTokenExpiresIn - 60);
                if (!ok.StoredCredential.IsEmpty)
                {
                    _account = new(ok.Username, ok.StoredCredential.ToByteArray());
                }
            }
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<LoginOk> LogInAsync(CancellationToken ct)
    {
        var request = new LoginRequest
        {
            ClientInfo = new ClientInfo { ClientId = Identity.ClientId, DeviceId = deviceId },
            StoredCredential = new StoredCredential { Username = _account.Username, Data = ByteString.CopyFrom(_account.Data) },
        };
        var answer = await PostAsync(request, ct);
        if (answer.Challenges is { Challenges_.Count: > 0 } challenges)
        {
            request.LoginContext = answer.LoginContext;
            request.ChallengeSolutions = new ChallengeSolutions();
            foreach (var challenge in challenges.Challenges_)
            {
                request.ChallengeSolutions.Solutions.Add(new ChallengeSolution
                {
                    Hashcash = Hashcash.Solve(answer.LoginContext.Span,
                        challenge.Hashcash ?? throw new InvalidDataException($"login5 wants a {challenge.ChallengeCase} challenge solved")),
                });
            }
            answer = await PostAsync(request, ct);
        }
        return answer.ResponseCase switch
        {
            LoginResponse.ResponseOneofCase.Ok => answer.Ok,
            LoginResponse.ResponseOneofCase.Error when answer.Error == LoginError.InvalidCredentials =>
                throw new RejectedException("login5 refused the login: InvalidCredentials"),
            LoginResponse.ResponseOneofCase.Error => throw new InvalidDataException($"login5 refused the login: {answer.Error}"),
            _ => throw new InvalidDataException("login5 answered neither yes nor no"),
        };
    }

    private async Task<LoginResponse> PostAsync(LoginRequest request, CancellationToken ct) =>
        await Protobuf.PostAsync(http, uri, request, LoginResponse.Parser, await clientToken.GetAsync(ct), ct);
}

/// <summary>login5's proof of work.</summary>
internal static class Hashcash
{
    /// <summary>Finds a suffix that gives SHA1(prefix + suffix) the wanted number of trailing zero bits.</summary>
    public static HashcashSolution Solve(ReadOnlySpan<byte> loginContext, HashcashChallenge challenge)
    {
        var started = Stopwatch.GetTimestamp();
        var data = new byte[challenge.Prefix.Length + 16];
        challenge.Prefix.CopyTo(data, 0);
        var counters = data.AsSpan(^16..);
        SHA1.HashData(loginContext).AsSpan(12, 8).CopyTo(counters);
        Span<byte> hash = stackalloc byte[SHA1.HashSizeInBytes];
        while (true)
        {
            SHA1.HashData(data, hash);
            if (TrailingZeros(hash) >= challenge.Length)
            {
                return new HashcashSolution
                {
                    Suffix = ByteString.CopyFrom(counters),
                    Duration = Duration.FromTimeSpan(Stopwatch.GetElapsedTime(started)),
                };
            }
            Increment(counters[..8]);
            Increment(counters[8..]);
        }
    }

    internal static int TrailingZeros(ReadOnlySpan<byte> hash)
    {
        var last = hash.LastIndexOfAnyExcept((byte)0);
        return last < 0 ? hash.Length * 8 : (hash.Length - 1 - last) * 8 + BitOperations.TrailingZeroCount(hash[last]);
    }

    internal static void Increment(Span<byte> number)
    {
        for (var i = number.Length - 1; i >= 0 && ++number[i] == 0; i--)
        {
        }
    }
}

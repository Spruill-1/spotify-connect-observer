using System.Text.Json;

namespace ConnectObserver;

/// <summary>What the user opens, and types if asked, to approve the observer.</summary>
internal sealed record PairingCode(string Url, string Code, DateTimeOffset ExpiresAt);

/// <summary>Signs in without a browser of its own: OAuth's device flow (RFC 8628).</summary>
internal sealed class Pairing(Endpoints endpoints, HttpClient http)
{
    private static readonly string[] Scopes =
    [
        "app-remote-control", "playlist-modify", "playlist-modify-private", "playlist-modify-public", "playlist-read",
        "playlist-read-collaborative", "playlist-read-private", "streaming", "ugc-image-upload", "user-follow-modify",
        "user-follow-read", "user-library-modify", "user-library-read", "user-modify", "user-modify-playback-state",
        "user-modify-private", "user-personalized", "user-read-birthdate", "user-read-currently-playing", "user-read-email",
        "user-read-play-history", "user-read-playback-position", "user-read-playback-state", "user-read-private",
        "user-read-recently-played", "user-top-read",
    ];

    /// <summary>The device authorization answer. "device_code" is the secret half of the code.</summary>
    private sealed record Authorization(string? DeviceCode, string? UserCode, string? VerificationUri, string? VerificationUriComplete,
        int ExpiresIn, int Interval);

    private sealed record TokenAnswer(string? AccessToken, string? Error);

    /// <summary>
    /// Waits for the user to approve a code, and returns an access token. A
    /// code that expires or is declined is an <see cref="InvalidDataException"/>.
    /// </summary>
    /// <param name="show">Gets the code, and null once it is of no more use</param>
    public async Task<string> RunAsync(Action<PairingCode?> show, CancellationToken ct)
    {
        var body = await PostAsync(endpoints.PairingCode, new() { ["client_id"] = Identity.ClientId, ["scope"] = string.Join(' ', Scopes) }, ct);
        var code = JsonSerializer.Deserialize<Authorization>(body, Json.Options);
        if (code is not { DeviceCode: { } secret, UserCode: { } userCode, VerificationUri: { } url })
        {
            throw new InvalidDataException("Spotify gave no pairing code");
        }
        var expires = DateTimeOffset.UtcNow.AddSeconds(code.ExpiresIn > 0 ? code.ExpiresIn : 600);
        var interval = TimeSpan.FromSeconds(code.Interval > 0 ? code.Interval : 5);
        show(new PairingCode(code.VerificationUriComplete is { Length: > 0 } complete ? complete : url, userCode, expires));
        try
        {
            while (DateTimeOffset.UtcNow < expires)
            {
                await Task.Delay(interval, ct);
                TokenAnswer? answer;
                try
                {
                    body = await PostAsync(endpoints.PairingToken, new()
                    {
                        ["client_id"] = Identity.ClientId,
                        ["device_code"] = secret,
                        ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    }, ct);
                    answer = JsonSerializer.Deserialize<TokenAnswer>(body, Json.Options);
                }
                catch (Exception e) when (e.IsTransient(ct))
                {
                    continue; // the user may be approving it right now
                }
                switch (answer)
                {
                    case { AccessToken: { Length: > 0 } token }:
                        return token;
                    case { Error: "authorization_pending" }:
                        break;
                    case { Error: "slow_down" }:
                        interval += TimeSpan.FromSeconds(5);
                        break;
                    default:
                        throw new InvalidDataException($"the pairing failed: {answer?.Error ?? "no token"}");
                }
            }
            throw new InvalidDataException("the pairing code expired");
        }
        finally
        {
            show(null);
        }
    }

    private async Task<byte[]> PostAsync(Uri uri, Dictionary<string, string> form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        using var response = await http.PostAsync(uri, content, ct);
        return (int)response.StatusCode >= 500
            ? throw new HttpRequestException($"{uri.Host} answered {(int)response.StatusCode}", null, response.StatusCode)
            : await response.Content.ReadAsByteArrayAsync(ct); // a refusal has a body too
    }
}

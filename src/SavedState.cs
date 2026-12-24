using System.Security.Cryptography;
using System.Text.Json;

namespace ConnectObserver;

/// <summary>
/// What outlives the process, in state.json: the device id, and the
/// credentials the accesspoint issued at pairing, which are tied to that id.
/// go-librespot's file of that name has the same fields.
/// </summary>
internal sealed class SavedState
{
    public sealed record Credentials(string Username, byte[] Data);

    private sealed record Content(string? DeviceId, Credentials? Credentials);

    private readonly string _path;

    public string DeviceId { get; }
    public Credentials? Account { get; private set; }

    public SavedState(string directory)
    {
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _path = Path.Combine(directory, "state.json");
        var saved = File.Exists(_path) ? JsonSerializer.Deserialize<Content>(File.ReadAllBytes(_path), Json.Options) : null;
        Account = saved?.Credentials is { Username: { Length: > 0 }, Data: { Length: > 0 } } account ? account : null;
        if (saved?.DeviceId is { Length: 40 } id)
        {
            DeviceId = id;
        }
        else
        {
            DeviceId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));
            Save();
        }
    }

    public void Paired(Credentials account)
    {
        Account = account;
        Save();
    }

    private void Save()
    {
        var temporary = _path + ".tmp";
        File.Delete(temporary);
        using (var file = new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        {
            JsonSerializer.Serialize(file, new Content(DeviceId, Account), Json.Options);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, _path, overwrite: true);
    }
}

internal static class Json
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

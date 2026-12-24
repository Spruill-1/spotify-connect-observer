// A Spotify Connect observer: it signs in to an account as a hidden device that
// can't play, watches what the account's devices do, moves playback between
// them on request, and lists albums and playlists. README.md has the details.
//
// Derived from go-librespot (https://github.com/devgianlu/go-librespot).
// GPL-3.0; see LICENSE and NOTICE.

using ConnectObserver;

string data = "", name = "observer", listen = "127.0.0.1:3678";
foreach (var arg in args)
{
    switch (arg.Split('=', 2))
    {
        case ["--data", { Length: > 0 } v]: data = v; break;
        case ["--name", { Length: > 0 } v]: name = v; break;
        case ["--listen", { Length: > 0 } v]: listen = v; break;
        default: return Usage();
    }
}
if (data == "")
{
    return Usage();
}

var log = new Log(Console.Error);
using var http = Http.Create();
var observer = new Observer(new Endpoints(), new SavedState(data), name, http, log);
await using var api = Api.Create(observer, listen, log);
await api.StartAsync();
log.Info($"{Identity.Name} {Identity.Version} listening on {listen}");
try
{
    await observer.RunAsync(api.Lifetime.ApplicationStopping);
}
catch (OperationCanceledException) when (api.Lifetime.ApplicationStopping.IsCancellationRequested)
{
}
await api.StopAsync();
return 0;

static int Usage()
{
    Console.Error.WriteLine("usage: spotify-connect-observer --data=DIR [--name=DEVICE NAME] [--listen=127.0.0.1:3678]");
    return 2;
}

# spotify-connect-observer

A small Spotify Connect observer in C#. It signs in to an account as a device that no app lists and that can't play, and it offers a local HTTP API to:

- see the account's Connect devices, and what they are doing
- move playback from one to another
- list the tracks of albums, playlists, artists and shows, with their metadata

It never plays, downloads or decrypts audio.

It is a partial C# port of [go-librespot](https://github.com/devgianlu/go-librespot) and is licensed under the [GPL-3.0](LICENSE); [NOTICE](NOTICE) says what comes from where. It speaks Spotify's private client protocol, which may change at any time. It is not affiliated with Spotify.

## Running it

```
dotnet publish src -c Release -r linux-x64 --self-contained -o out
out/spotify-connect-observer --data=DIR [--name="DEVICE NAME"] [--listen=127.0.0.1:3678]
```

`DIR/state.json` holds the device id and the sign-in, so treat it as a password. The file has the layout of go-librespot's, and a sign-in made by go-librespot keeps working.

Without a sign-in, it asks Spotify for a pairing code and offers it at `/auth/code`. It never logs the code. When Spotify refuses the stored sign-in, it offers a new code, and tries the old sign-in again if nobody uses it. It reconnects by itself after any outage.

## HTTP API

There is no access control: keep it on loopback. Answers are JSON. Every path but `/auth/code` and `/events` answers `204` while there is no session.

| | |
|---|---|
| `GET /status` | `{username, device_id}` |
| `GET /auth/code` | `{url, code, expires_at}` while it waits to be paired, otherwise `204` |
| `GET /connect/devices` | `{active_device_id, devices: [{id, name, type, is_self, is_active}], now_playing}`, where `now_playing` is null or `{track_uri, context_uri, playing, paused}`; `404` until Spotify has said |
| `POST /connect/transfer` | `{device_id, paused}`: moves playback there, paused or as it is. `204`, or `404` for an unknown device, or `502` when Spotify refuses |
| `GET /context/tracks?uri=` | `{uri, ready, tracks: [{uri, track}]}`; `400` for a URI that names no context |
| `GET /events` | A websocket that sends `{"type": "cluster", "data": ...}` with the answer of `/connect/devices` whenever that changes |

`/context/tracks` works in the background, so poll it. `ready` turns true once the list is complete, and each `track` is null until its metadata has come in: `{uri, name, artist_names, album_name, album_uri, album_cover_url, release_date, disc_number, track_number, duration}`. `release_date` is `2004-06-15`, `2004-06` or `2004`. Metadata is fetched 100 tracks at a time, one batch a second. For an episode, the show stands for the album and the artist.

## How it works

| | |
|---|---|
| `Observer` (`Session.cs`) | Signs in, holds the connections, and announces the device |
| `AccessPoint`, `Shannon`, `DiffieHellman` | The encrypted accesspoint connection: turns a pairing into lasting credentials |
| `Pairing`, `Tokens` | OAuth's device flow, and the client and access tokens |
| `Dealer` | The websocket Spotify pushes cluster updates over |
| `SpClient` | The HTTP API of Spotify's own clients |
| `Contexts`, `Listings` | Lists and describes tracks |
| `Api` | The local HTTP API |

## Tests

```
dotnet test --solution SpotifyConnectObserver.slnx
```

They run the whole program against `tests/FakeSpotify.cs`, a stand-in for the services above. No account is needed.

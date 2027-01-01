# Jellyfin Live TV shared code

Code shared by four Jellyfin plugins: [BBC TV](https://github.com/tescophil/jellyfin-plugin-bbc-livetv),
[Pluto TV](https://github.com/tescophil/jellyfin-plugin-plutotv),
[Plex TV](https://github.com/tescophil/jellyfin-plugin-plextv) and
[Samsung TV](https://github.com/tescophil/jellyfin-plugin-samsungtv).

**This is not a plugin, and there is nothing here to install.** Each plugin builds this code into itself.

## What's in `common/`

| File | What it does |
|---|---|
| `ChannelDedupe.cs` | Leaves a channel out when a higher-priority tuner already has a working copy, or the plugin itself lists it twice |
| `CopyOnRetry.cs` | Has Jellyfin copy the video again, not re-encode it, when a browser retries a channel |
| `FirstOpen.cs` | Saves a channel's details for Jellyfin the first time it is opened, so Jellyfin skips its three-second wait |
| `CpuUse.cs` | CPU figures for the machine, Jellyfin and each stream |
| `LogoCanvas.cs` | Puts channel logos on evenly sized cards |
| `Subtitles.cs` | Finds and remembers which channels carry subtitles, in what form, and whether words were seen in them |
| `LiveSubtitles.cs` | Keeps the last minutes of those subtitles and shares them with the Now and Next plugin |
| `RecordingSubtitles.cs` | Saves those subtitles as an `.srt` file next to each of Jellyfin's recordings, any number at once |
| `RecordedTs.cs` | Reads from a recorded file which stream it is a copy of, and when it starts and ends |
| `TsPtsTracker.cs` | Reads the picture timestamps of an MPEG-TS stream as it passes |
| `RefreshStatus.cs` | What a settings page shows while channels refresh, taken from Jellyfin's own task so it matches the dashboard |
| `EndedProgrammes.cs` | Clears the plugin's own ended programmes out of Jellyfin's guide in bulk, so its guide refresh doesn't delete them one by one (Jellyfin 12) |
| `OwnTuner.cs` | Tells the plugin's own channels from other tuners' channels of the same name, by Jellyfin's channel id |
| `ProgrammeKinds.cs` | Sorts programmes into Movies, Sports, News and Kids |

`Common.props` compiles them all. A plugin's project file imports it, so a new file here needs no change there.

## What's in `streaming/`

The streaming engine, for plugins whose service stitches programmes and ads together from separate pieces. The BBC plugin
doesn't import it: its streams need no repairs.

| File | What it does |
|---|---|
| `StreamSource.cs` | What a plugin tells the engine about its service: name, User-Agent, extra headers, what to hide in logs, settings |
| `HlsFeeder.cs` | Follows a channel's playlist, downloads and decrypts it, and finds sound for ads that have none |
| `TsRemapper.cs`, `TsPtsTracker.cs` | Joins the pieces into one stream with steady timestamps, filling missing sound with silence |
| `DashAdSound.cs` | Takes an ad's sound from the DASH version of the channel |
| `StreamRemuxer.cs`, `VideoPlan.cs` | Runs ffmpeg, restarts it when it stops, and copies or re-encodes the picture |
| `HealthChecker.cs` | Checks whether a channel really plays: its playlists, its newest segment and, if wanted, a few decoded frames |
| `RequestPacer.cs` | Spreads out bulk requests, slows the checks while someone watches, and stops for a minute after "too many requests" |
| `SubtitleFollower.cs`, `WebVtt.cs` | Follow a channel's WebVTT track beside the picture and time it on the clock of the stream sent to Jellyfin |
| `ISubtitleFollower.cs` | What a service with subtitles outside its HLS playlist (the BBC) brings instead of `SubtitleFollower` |
| `UnavailableMessage.cs`, `unavailable.png` | The "Sorry, this channel is temporarily unavailable" video, with the channel's logo, sent while a channel can't be played (`tools/make_unavailable.py` draws the words) |
| `TooHeavyFilter.cs`, `RealTimeCheck.cs`, `FfmpegLog.cs`, `tooheavy.png` | Stops Jellyfin re-encoding a channel for a player when the server can't do it in real time, and shows that viewer a message. Register the filter after `CopyOnRetryFilter` |
| `KeepAliveOutput.cs` | Keeps Jellyfin's stream open while the service is slow |
| `ActiveStreams.cs`, `StreamStats.cs`, `Activity.cs` | What the settings page shows: streams running, counts and the log |

To use it, a plugin imports `streaming/Streaming.props` as well as `Common.props`, registers a `StreamSource`,
`StreamRemuxer` and `HealthChecker` as services, and sets `StreamStats.Location`.

## How the plugins use it

Each plugin has this repo as a git submodule in `shared/`, fixed at one commit. A change here reaches a plugin only
when that plugin moves to a newer commit:

```
git submodule update --remote shared
git commit -am "Update the shared code"
```

A plugin has to be cloned with `git clone --recurse-submodules`, or have `git submodule update --init` run afterwards.

## Rules for code in here

- Nothing specific to one plugin: pass it in instead.
- It has to build for Jellyfin 12 and 10.11 without compiler warnings, which the BBC plugin treats as errors.

## Subtitles with recordings

A plugin turns this on by registering a `RecordingSubtitlesOptions` and `RecordingSubtitles` as a hosted service. A
recording is matched to a stream by the id inside the recorded file, never by channel, so overlapping recordings and
viewers of one channel can't get mixed up, and each plugin only finds its own streams.

## Tests

```
dotnet test tests
dotnet test tests -p:JellyfinTarget=10.11
```

The test that runs a whole stream through ffmpeg is skipped when ffmpeg isn't installed.

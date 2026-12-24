# Jellyfin Live TV shared code

Code used by three Jellyfin plugins: [BBC TV](https://github.com/tescophil/jellyfin-plugin-bbc-livetv),
[Pluto TV](https://github.com/tescophil/jellyfin-plugin-plutotv) and
[Plex TV](https://github.com/tescophil/jellyfin-plugin-plextv).

**This is not a plugin, and there is nothing here to install.** Each plugin builds this code into itself.

## What's in `common/`

| File | What it does |
|---|---|
| `ChannelDedupe.cs` | Leaves a channel out when a higher-priority tuner already has a working copy |
| `CopyOnRetry.cs` | Has Jellyfin copy the video again, not re-encode it, when a browser retries a channel |
| `CpuUse.cs` | CPU figures for the machine, Jellyfin and each stream |
| `LogoCanvas.cs` | Puts channel logos on evenly sized cards |
| `ProgrammeKinds.cs` | Sorts programmes into Movies, Sports, News and Kids |

`Common.props` compiles them all. A plugin's project file imports it, so a new file here needs no change there.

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

## Tests

```
dotnet test tests
dotnet test tests -p:JellyfinTarget=10.11
```

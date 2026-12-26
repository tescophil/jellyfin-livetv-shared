using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>Subtitles saved next to recordings, with several streams, recordings and viewers going at once.</summary>
[Collection("ffmpeg")]
public sealed class RecordingSubtitlesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("recording-subtitles").FullName;
    private readonly ConcurrentDictionary<string, string> _active = new(); // timer id -> file
    private readonly ConcurrentBag<Guid> _refreshed = new();
    private readonly ConcurrentQueue<string> _notes = new();
    private bool _enabled = true;

    private string Work => Path.Combine(_folder, "work");

    public void Dispose() => Directory.Delete(_folder, true);

    /// <summary>Two recordings and a viewer on one shared stream, plus a stream of its own for the same channel, plus another channel.</summary>
    [FfmpegFact]
    public async Task EveryRecordingGetsItsOwnSubtitles()
    {
        using var shared = new LiveSubtitles("Test") { Language = "en-GB" };
        using var second = new LiveSubtitles("Test") { Language = "en" };
        using var other = new LiveSubtitles("Test") { Language = "es" };
        using var otherPlugin = new LiveSubtitles("Test");
        LiveSubtitles.Running.TryRemove(otherPlugin.Id, out _);
        var a = await RecordAsync("a", shared, 100);
        var b = await RecordAsync("b", shared, 110); // began ten seconds later, in the stream a is recorded from
        var c = await RecordAsync("c", second, 5000);
        var d = await RecordAsync("d", other, 40);
        var e = await RecordAsync("e", otherPlugin, 40);

        using var service = await StartAsync();
        await Until(() => _notes.Count(n => n.StartsWith("Saving", StringComparison.Ordinal)) == 4);
        shared.Answer(0); // someone watches it too, with subtitles on
        shared.Add(99, 101, "Before and into a");
        shared.Add(105, 107, "Only in a");
        shared.Add(112, 113, "In both");
        shared.Add(113, 114, "In both"); // carries on
        second.Add(5001.5, 5002.25, "Its own\nclock");
        other.Add(41, 42, "Hola");
        otherPlugin.Add(41, 42, "Not ours");
        shared.Add(119, 125, "Past the end of a");

        _active.TryRemove("a", out _); // b, and the viewer, carry on with the stream
        await Until(() => File.Exists(Srt(a, "en")));
        Assert.StartsWith("1\r\n00:00:00,000 --> 00:00:01,0", File.ReadAllText(Srt(a, "en")), StringComparison.Ordinal);
        Assert.Equal(["0-1 Before and into a", "5-7 Only in a", "12-14 In both", "19-20 Past the end of a"], Cues(Srt(a, "en")));
        Assert.False(File.Exists(Srt(b, "en")));
        Assert.True(shared.Wanted);
        Assert.True(shared.Recorded);

        shared.Add(127, 128, "Only in b");
        _active.Clear();
        shared.Dispose();
        second.Dispose();
        await Until(() => new[] { Srt(b, "en"), Srt(c, "en"), Srt(d, "es") }.All(File.Exists));
        Assert.Equal(["2-4 In both", "9-15 Past the end of a", "17-18 Only in b"], Cues(Srt(b, "en")));
        Assert.Equal(["1.5-2.3 Its own clock"], Cues(Srt(c, "en")));
        Assert.Equal(["1-2 Hola"], Cues(Srt(d, "es")));
        Assert.False(File.Exists(Srt(e, "en")) || File.Exists(Path.ChangeExtension(e, ".srt")));
        await Until(() => _refreshed.Count == 4 && Directory.GetFiles(Work).Length == 0);
        Assert.False(other.Recorded);
        Assert.False(other.Wanted); // nobody watches it with subtitles, so nothing is fetched any more
    }

    [FfmpegFact]
    public async Task ARestartHalfwayKeepsWhatThereWas()
    {
        using var live = new LiveSubtitles("Test") { Language = "en" };
        var first = await RecordAsync("first", live, 0);
        using (var service = await StartAsync())
        {
            await Until(() => live.Recorded);
            live.Add(2, 3, "Kept");
            await service.StopAsync(CancellationToken.None);
        }

        Assert.False(live.Recorded);
        File.AppendAllText(Directory.GetFiles(Work).Single(), "{\"Id\":9,\"Sta"); // and the power went while writing
        _active.Clear();
        live.Dispose();
        using var again = await StartAsync();
        await Until(() => File.Exists(Srt(first, "en")));
        Assert.Equal(["2-3 Kept"], Cues(Srt(first, "en")));
        await Until(() => Directory.GetFiles(Work).Length == 0);
    }

    [FfmpegFact]
    public async Task NothingIsLeftBehindWhenThereIsNothingToSave()
    {
        using var quiet = new LiveSubtitles("Test");
        using var deleted = new LiveSubtitles("Test");
        using var converted = new LiveSubtitles("Test");
        using var mine = new LiveSubtitles("Test") { Language = "en" };
        var a = await RecordAsync("quiet", quiet, 0);
        var b = await RecordAsync("deleted", deleted, 0);
        var c = await RecordAsync("converted", converted, 0);
        var d = await RecordAsync("mine", mine, 0);
        File.WriteAllText(Srt(d, "en"), "mine");
        using var service = await StartAsync();
        await Until(() => new[] { quiet, deleted, converted, mine }.All(l => l.Recorded));
        foreach (var live in new[] { deleted, converted, mine })
        {
            live.Add(1, 2, "Hello");
        }

        File.Delete(b);
        File.Move(c, Path.ChangeExtension(c, ".mkv"));
        _enabled = false;
        var late = await RecordAsync("late", mine, 0);
        _active.Clear();
        await Until(() => _notes.Count >= 8 && Directory.GetFiles(Work).Length == 0);
        Assert.False(File.Exists(Path.ChangeExtension(a, ".srt")) || File.Exists(Path.ChangeExtension(b, ".srt")) || File.Exists(Srt(late, "en")));
        Assert.Equal(["1-2 Hello"], Cues(Path.ChangeExtension(c, ".srt"))); // no language known
        Assert.Equal("mine", File.ReadAllText(Srt(d, "en")));
    }

    /// <summary>A stream that has been on for over a day: its file starts just before the 33-bit clock starts again.</summary>
    [FfmpegFact]
    public async Task ClockThatStartsAgain()
    {
        using var live = new LiveSubtitles("Test") { Language = "en" };
        var start = RecordedTs.Wrap - 5;
        var file = await RecordAsync("long", live, start);
        using var service = await StartAsync();
        await Until(() => live.Recorded);
        live.Add(start + 8, start + 9, "After");
        _active.Clear();
        live.Dispose();
        await Until(() => File.Exists(Srt(file, "en")));
        Assert.Equal(["8-9 After"], Cues(Srt(file, "en")));
    }

    private static string Srt(string video, string language) => Path.ChangeExtension(video, $".{language}.srt");

    /// <summary>To a tenth of a second: the sound of a file starts a fiftieth of a second before its picture.</summary>
    private static List<string> Cues(string srt) =>
        File.ReadAllText(srt).Split("\r\n\r\n", StringSplitOptions.RemoveEmptyEntries).Select(c => c.Split("\r\n")).Select(l =>
        {
            var times = l[1].Split(" --> ").Select(t => Math.Round(TimeSpan.Parse(t.Replace(',', '.'), CultureInfo.InvariantCulture).TotalSeconds, 1));
            return string.Join('-', times.Select(t => t.ToString(CultureInfo.InvariantCulture))) + " " + string.Join(' ', l.Skip(2));
        }).ToList();

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; !done(); i++)
        {
            Assert.True(i < 200, "it never happened");
            await Task.Delay(50);
        }
    }

    /// <summary>Twenty seconds of a stream as Jellyfin writes them to disk: cut anywhere, not at a packet.</summary>
    private async Task<string> RecordAsync(string timer, LiveSubtitles live, double start)
    {
        // ffmpeg starts a file at 1.4 s, and the sound a little before the picture.
        var ts = await StreamRemuxerTests.MakeAsync("320x240", 20, ["-f", "lavfi", "-i", "sine=440:r=48000", "-c:a", "aac", "-shortest", "-muxdelay", "0", "-muxpreload", "0", "-output_ts_offset", FormattableString.Invariant($"{start}"), "-metadata", "service_name=" + live.Id]);
        var file = Path.Combine(_folder, timer + ".ts");
        await File.WriteAllBytesAsync(file, ts[50..]);
        live.SetEdge(start + 20);
        _active[timer] = file;
        return file;
    }

    private async Task<RecordingSubtitles> StartAsync()
    {
        var service = new RecordingSubtitles(
            Fake<ILiveTvManager>((m, a) => m == "GetTimers" ? Task.FromResult(new QueryResult<TimerInfoDto>(_active.Keys.Select(k => new TimerInfoDto { ExternalId = k, ChannelName = "Channel " + k }).ToArray())) : null),
            Fake<IRecordingsManager>((m, a) => m == "GetActiveRecordingPath" ? _active.GetValueOrDefault((string)a![0]!) : null),
            Fake<ILibraryManager>((m, a) => m == "FindByPath" ? new Movie { Id = Guid.NewGuid() } : null),
            Fake<ILibraryMonitor>((m, a) => null),
            Fake<IProviderManager>((m, a) =>
            {
                if (m == "QueueRefresh")
                {
                    _refreshed.Add((Guid)a![0]!);
                }

                return null;
            }),
            Fake<IFileSystem>((m, a) => null),
            new RecordingSubtitlesOptions { Enabled = () => _enabled, Folder = () => Work, Note = (message, _, _) => _notes.Enqueue(message) },
            NullLogger<RecordingSubtitles>.Instance)
        {
            Every = TimeSpan.FromMilliseconds(100),
            Linger = TimeSpan.FromMilliseconds(500)
        };
        await service.StartAsync(CancellationToken.None);
        return service;
    }

    private static T Fake<T>(Func<string, object?[]?, object?> answer)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, Proxy>();
        ((Proxy)(object)proxy).Answer = answer;
        return proxy;
    }

    public class Proxy : DispatchProxy
    {
        public Func<string, object?[]?, object?> Answer { get; set; } = (_, _) => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Answer(targetMethod!.Name, args);
    }
}

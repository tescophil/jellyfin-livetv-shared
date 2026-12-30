using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Shared.Streaming;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>
/// Channels that send their clock in packets of their own, without any picture. Those kept their old counter while all others
/// got a new one, so ffmpeg took packets for lost and threw frames away: the picture broke up or never came (Sky News,
/// Sky Sports Classics and Sky Sports Stories, December 2026).
/// </summary>
[Collection("ffmpeg")]
public class ClockOnlyPacketTests
{
    [Fact]
    public void KeepsTheCounterOfThePacketBefore()
    {
        var remapper = new TsRemapper();
        using var output = new MemoryStream();
        foreach (var start in new[] { 50_000, 50_002 })
        {
            remapper.BeginSegment();
            remapper.Process(AddClocks(Ts.Segment(1, start * Ts.Second), 3), output);
        }

        var data = output.ToArray();
        int? last = null;
        var clocks = 0;
        for (var at = 0; at < data.Length; at += 188)
        {
            if ((((data[at + 1] & 0x1F) << 8) | data[at + 2]) != Ts.Video)
            {
                continue;
            }

            var payload = (data[at + 3] & 0x10) != 0;
            clocks += payload ? 0 : 1;
            if (last is { } before)
            {
                Assert.Equal(payload ? (before + 1) & 15 : before, data[at + 3] & 15);
            }

            last = data[at + 3] & 15;
        }

        Assert.True(clocks > 20);
    }

    [FfmpegFact]
    public async Task FfmpegKeepsEveryFrame()
    {
        string[] sound = ["-f", "lavfi", "-i", "sine=440:r=48000", "-c:a", "aac", "-shortest"];
        var made = await StreamRemuxerTests.MakeAsync("1280x720", 6, sound);
        var web = new FakeWeb().On("http://tv/1.ts", AddClocks(made, 2))
            .On("http://tv/a.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\n1.ts\n#EXT-X-ENDLIST\n");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var output = new MemoryStream();
        var opened = 0;
        await Engine.Remuxer(FfmpegFactAttribute.Path!, web).Run(
            (_, _) =>
            {
                if (++opened == 2)
                {
                    stop.Cancel();
                }

                return Task.FromResult("http://tv/a.m3u8");
            },
            output,
            stop.Token);

        Assert.Equal(Frames(made), Frames(output.ToArray()));

        static int Frames(byte[] ts) => Ts.Read(ts).Count(f => f.Pid == Ts.Video);
    }

    /// <summary>Puts a packet with only a clock reference before every n-th picture, numbered as the one before it.</summary>
    private static byte[] AddClocks(byte[] segment, int every)
    {
        using var output = new MemoryStream();
        var starts = 0;

        // The counters start somewhere in the middle, as they do on a stream joined part-way.
        const int Offset = 5;
        for (var at = 0; at + 188 <= segment.Length; at += 188)
        {
            var p = segment.AsSpan(at, 188).ToArray();
            if ((((p[1] & 0x1F) << 8) | p[2]) == Ts.Video)
            {
                p[3] = (byte)((p[3] & 0xF0) | ((p[3] + Offset) & 15));
                if ((p[1] & 0x40) != 0 && starts++ % every == 0)
                {
                    var clock = new byte[188];
                    Array.Fill(clock, (byte)0xFF);
                    clock[0] = 0x47;
                    clock[1] = (byte)(p[1] & 0x1F);
                    clock[2] = p[2];
                    clock[3] = (byte)(0x20 | ((p[3] - 1) & 15));
                    clock[4] = 183;
                    clock[5] = 0;
                    output.Write(clock);
                }
            }

            output.Write(p);
        }

        return output.ToArray();
    }
}

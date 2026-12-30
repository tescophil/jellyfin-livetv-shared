using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Shared.Streaming;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>
/// Channels whose packets sometimes end in the middle of a timestamp. One that went through uncorrected had ffmpeg make
/// hours of silence: it stopped reading, and every restart froze at the same place (Padel Time TV, December 2026).
/// </summary>
[Collection("ffmpeg")]
public class SplitHeaderTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(8)]
    [InlineData(11)]
    [InlineData(13)]
    [InlineData(16)]
    public void ATimestampSplitOverTwoPackets_IsCorrectedLikeAnyOther(int firstBytes)
    {
        var whole = Ts.Segment(1, 50_000 * Ts.Second);
        var split = Split(whole, 1, firstBytes);
        Assert.NotEqual(whole.Length, split.Length);

        Assert.Equal(Remap(whole), Remap(split));
    }

    [FfmpegFact]
    public async Task DoesNotFreezeFfmpeg()
    {
        string[] sound = ["-f", "lavfi", "-i", "sine=440:r=48000", "-c:a", "aac", "-shortest", "-output_ts_offset", "50000"];
        var web = new FakeWeb().On("http://tv/1.ts", await StreamRemuxerTests.MakeAsync("1280x720", 6, sound));
        sound[^1] = "50006";
        web.On("http://tv/2.ts", Split(await StreamRemuxerTests.MakeAsync("1280x720", 6, sound), 4, 8));
        sound[^1] = "50012";
        web.On("http://tv/3.ts", await StreamRemuxerTests.MakeAsync("1280x720", 6, sound))
            .On("http://tv/a.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\n1.ts\n#EXTINF:6,\n2.ts\n#EXTINF:6,\n3.ts\n#EXT-X-ENDLIST\n");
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

        var picture = Ts.Read(output.ToArray()).Where(f => f.Pid == Ts.Video).Select(f => f.Pts).ToList();
        Assert.InRange((picture.Max() - picture.Min()) / (double)Ts.Second, 17.5, 18.5);
    }

    private static List<(int Pid, long Pts)> Remap(byte[] segment)
    {
        var remapper = new TsRemapper();
        remapper.BeginSegment();
        using var output = new MemoryStream();
        remapper.Process(segment, output);
        return Ts.Read(output.ToArray()).Select(f => (f.Pid, f.Pts)).ToList();
    }

    /// <summary>Has every n-th frame start in a packet with only its first few bytes, the rest of that packet being filler.</summary>
    internal static byte[] Split(byte[] segment, int every, int firstBytes)
    {
        using var output = new MemoryStream();
        var starts = 0;
        for (var at = 0; at + 188 <= segment.Length; at += 188)
        {
            var p = segment.AsSpan(at, 188);
            var control = (p[3] >> 4) & 3;
            var from = control == 3 ? 5 + p[4] : 4;
            if ((p[1] & 0x40) == 0 || (control & 1) == 0 || from + 19 > 188 || p[from] != 0 || p[from + 1] != 0 || p[from + 2] != 1 || starts++ % every != 0)
            {
                output.Write(p);
                continue;
            }

            // The clock reference, if any, stays in the first of the two.
            var extra = control == 3 ? p[5..from].ToArray() : new byte[1];
            Write(p, p[1], extra, p.Slice(from, firstBytes));
            Write(p, (byte)(p[1] & ~0x40), new byte[1], p[(from + firstBytes)..]);
        }

        return output.ToArray();

        void Write(ReadOnlySpan<byte> packet, byte second, byte[] extra, ReadOnlySpan<byte> payload)
        {
            var made = new byte[188];
            Array.Fill(made, (byte)0xFF);
            packet[..4].CopyTo(made);
            made[1] = second;
            made[3] = (byte)(packet[3] | 0x30);
            made[4] = (byte)(183 - payload.Length);
            extra.AsSpan(0, Math.Min(extra.Length, made[4])).CopyTo(made.AsSpan(5));
            payload.CopyTo(made.AsSpan(188 - payload.Length));
            output.Write(made);
        }
    }
}

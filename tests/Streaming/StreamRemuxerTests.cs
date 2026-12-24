using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>Running ffmpeg, and what is sent to Jellyfin.</summary>
public class StreamRemuxerTests
{
    [Fact]
    public void CopiesThePictureByDefault() => Assert.Equal(
        "-hide_banner -nostats -loglevel warning -f mpegts -fflags +genpts+discardcorrupt -i pipe:0 -map 0:v:0 -map 0:a:0? -c:v copy "
        + "-c:a aac -b:a 192k -af aresample=async=1 -dts_delta_threshold 100000 -max_muxing_queue_size 2048 -output_ts_offset 12.500 "
        + "-f mpegts -mpegts_flags +resend_headers pipe:1",
        string.Join(' ', StreamRemuxer.BuildArguments(12.5)));

    [Theory]
    [InlineData("Copy", false, false, "copy", false)]
    [InlineData(null, true, false, "copy", false)]
    [InlineData("720p", false, false, "libx264", false)]
    [InlineData("1080p", true, false, "h264_vaapi", true)]
    [InlineData("1080p", true, true, "libx264", false)]
    public void PicksTheEncoder(string? mode, bool hardwareOn, bool software, string encoder, bool hardware)
    {
        var options = new EncodingOptions { EnableHardwareEncoding = hardwareOn, HardwareAccelerationType = HardwareAccelerationType.vaapi };
        var plan = VideoPlan.Create(mode, options, software);
        Assert.Equal((encoder, hardware), (plan.Encoder, plan.Hardware));
    }

    [Fact]
    public async Task KeepsJellyfinsStreamAliveWithoutBreakingAPacket()
    {
        using var output = new MemoryStream();
        var data = Ts.Segment(1, 0);
        await using (var keep = Engine.KeepAlive(output, "Test", TimeSpan.FromSeconds(1)))
        {
            await Task.Delay(2500);
            Assert.Equal(0, output.Length); // nothing before the stream has started
            await keep.WriteAsync(data.AsMemory(0, 1000), CancellationToken.None);
            await Task.Delay(3500);
            Assert.InRange(keep.KeepAlives, 1, 3);
            await keep.WriteAsync(data.AsMemory(1000), CancellationToken.None);
        }

        var sent = output.ToArray();
        Assert.Equal(Ts.Read(data), Ts.Read(sent).Where(f => f.Pid != 0x1FFF));
        Assert.Contains(Enumerable.Range(0, sent.Length / 188), i => sent[(i * 188) + 1] == 0x1F && sent[(i * 188) + 2] == 0xFF);
    }

    /// <summary>
    /// With the real ffmpeg: a programme, an ad with other track ids and no sound, the programme again; then the session
    /// ends and the stream carries on from a new one.
    /// </summary>
    [FfmpegFact]
    public async Task OneSteadyStreamThroughAnAdBreakAndARestart()
    {
        var web = new FakeWeb();
        string[] sound = ["-f", "lavfi", "-i", "sine=440:r=48000", "-c:a", "aac", "-shortest"];
        web.On("http://tv/1.ts", await MakeAsync("1280x720", 3, sound))
            .On("http://tv/x_ad/2.ts", await MakeAsync("640x360", 3, ["-streamid", "0:481"]))
            .On("http://tv/3.ts", await MakeAsync("1280x720", 3, sound))
            .On("http://tv/a.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:3\n#EXTINF:3,\n1.ts\n#EXT-X-DISCONTINUITY\n#EXTINF:3,\nx_ad/2.ts\n#EXT-X-DISCONTINUITY\n#EXTINF:3,\n3.ts\n#EXT-X-ENDLIST\n");
        var fresh = new List<bool>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var output = new MemoryStream();
        var remuxer = Engine.Remuxer(FfmpegFactAttribute.Path!, web);
        var run = remuxer.Run(
            (isFresh, _) =>
            {
                fresh.Add(isFresh);
                if (fresh.Count == 3)
                {
                    stop.Cancel();
                }

                return Task.FromResult("http://tv/a.m3u8");
            },
            output,
            stop.Token);
        await run;

        Assert.Equal([false, true], fresh.Take(2));
        var frames = Ts.Read(output.ToArray());
        // ffmpeg puts several frames of silence in one packet, so sound may step by up to half a second. The picture
        // waits up to a fifth of a second at a join for the piece before it to finish its sound.
        foreach (var (pid, step) in new[] { (Ts.Video, 18_000), (Ts.Audio, 45_000) })
        {
            var pts = frames.Where(f => f.Pid == pid).Select(f => f.Pts).ToList();
            Assert.InRange((pts[^1] - pts[0]) / (double)Ts.Second, 17.5, 18.7);
            Assert.All(Enumerable.Range(1, pts.Count - 1), i => Assert.InRange(pts[i] - pts[i - 1], 1, step));
        }
    }

    private static async Task<byte[]> MakeAsync(string size, int seconds, string[] more)
    {
        var file = Path.GetTempFileName();
        try
        {
            string[] args = ["-v", "error", "-y", "-f", "lavfi", "-i", $"testsrc=s={size}:r=30:d={seconds}", .. more,
                "-c:v", "libx264", "-preset", "ultrafast", "-bf", "0", "-g", "30", "-t", $"{seconds}", "-f", "mpegts", file];
            using var p = Process.Start(new ProcessStartInfo(FfmpegFactAttribute.Path!, args) { RedirectStandardError = true })!;
            var error = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            Assert.True(p.ExitCode == 0, error);
            return await File.ReadAllBytesAsync(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private sealed class FfmpegFactAttribute : FactAttribute
    {
        public FfmpegFactAttribute() => Skip = Path == null ? "ffmpeg isn't installed" : null!;

        public static string? Path { get; } = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(System.IO.Path.PathSeparator)
            .Select(d => System.IO.Path.Join(d, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg")).FirstOrDefault(File.Exists);
    }
}

using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Jellyfin.Plugin.Shared.Picture;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>The picture size read from a stream.</summary>
[Collection("ffmpeg")]
public sealed class PictureScanTests
{
    [FfmpegTheory]
    [InlineData("1920x1080", "libx264 -preset ultrafast", "h264", "1080p")]
    [InlineData("1920x1080", "libx264 -preset medium -x264-params cqm=jvt", "h264", "1080p")]
    [InlineData("1280x720", "libx264 -profile:v baseline", "h264", "720p")]
    [InlineData("1024x576", "libx264 -flags +ildct+ilme -x264-params tff=1", "h264", "576i")]
    [InlineData("1920x800", "libx264 -pix_fmt yuv422p10le", "h264", "1080p")]
    [InlineData("3840x2160", "libx265 -preset ultrafast -x265-params log-level=error", "hevc", "2160p")]
    [InlineData("1918x1078", "libx265 -preset ultrafast -pix_fmt yuv420p10le -x265-params log-level=error:temporal-layers=3", "hevc", "1078p")]
    [InlineData("720x576", "mpeg2video -q:v 4", "mpeg2video", "576p")]
    public async Task ItIsReadRight(string size, string encoder, string codec, string label)
    {
        var data = await MakeAsync(size, encoder);

        // From the middle of a packet on, in pieces of any size.
        var scan = new PictureScan();
        for (int at = 100, n = 1; at < data.Length; at += n, n = (n * 7 % 4001) + 1)
        {
            scan.Feed(data.AsSpan(at, Math.Min(n, data.Length - at)));
        }

        Assert.Equal(codec, scan.Last?.Codec);
        Assert.Equal(size, $"{scan.Last!.Width}x{scan.Last.Height}");
        Assert.Equal(label, scan.Last.Label);
    }

    [FfmpegFact]
    public async Task AChangeOfSizeIsSeen()
    {
        var scan = new PictureScan();
        scan.Feed(await MakeAsync("1920x1080", "libx264 -preset ultrafast"));
        Assert.Equal("1080p", scan.Last?.Label);
        scan.Feed(await MakeAsync("1280x720", "libx264 -preset ultrafast"));
        Assert.Equal("720p", scan.Last?.Label);
    }

    [Fact]
    public void Rubbish_IsNoPicture()
    {
        var data = new byte[200_000];
        new Random(1).NextBytes(data);
        for (var i = 0; i < data.Length; i += 188)
        {
            data[i] = 0x47;
        }

        var scan = new PictureScan();
        scan.Feed(data);
        scan.Feed(new byte[1000]);
        Assert.Null(scan.Last);
    }

    private static async Task<byte[]> MakeAsync(string size, string encoder)
    {
        using var p = Process.Start(new ProcessStartInfo(
            FfmpegFactAttribute.Path!, $"-v error -f lavfi -i testsrc2=s={size}:r=25 -f lavfi -i sine -t 1 -g 5 -pix_fmt yuv420p -c:v {encoder} -c:a aac -f mpegts -") { RedirectStandardOutput = true })!;
        using var all = new System.IO.MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(all);
        await p.WaitForExitAsync();
        return all.ToArray();
    }
}

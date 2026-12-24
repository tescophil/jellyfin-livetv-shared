using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>Makes small MPEG-TS segments with known timestamps, one packet a frame, and reads them back.</summary>
internal static class Ts
{
    public const int Video = 0x100;
    public const int Audio = 0x101;
    public const long Second = 90000;
    public const long VideoStep = 3000;
    public const long AudioStep = 1920;

    /// <summary>A segment of <paramref name="seconds"/> whose frames all carry <paramref name="tag"/>.</summary>
    public static byte[] Segment(
        byte tag, long start, double seconds = 2, long? audioStart = null, bool video = true, bool audio = true,
        bool declareAudio = true, int videoPid = 0x100, int audioPid = 0x101, int pmtPid = 0x1000)
    {
        using var ms = new MemoryStream();
        ms.Write(Table(0, [0x00, 0xB0, 0x0D, 0, 1, 0xC1, 0, 0, 0, 1, (byte)(0xE0 | (pmtPid >> 8)), (byte)pmtPid]));
        var tracks = new List<byte>();
        if (video)
        {
            tracks.AddRange([0x1B, (byte)(0xE0 | (videoPid >> 8)), (byte)videoPid, 0xF0, 0]);
        }

        if (audio && declareAudio || declareAudio && !audio)
        {
            tracks.AddRange([0x0F, (byte)(0xE0 | (audioPid >> 8)), (byte)audioPid, 0xF0, 0]);
        }

        var pcr = video ? videoPid : audioPid;
        ms.Write(Table(pmtPid, [
            0x02, 0xB0, (byte)(13 + tracks.Count), 0, 1, 0xC1, 0, 0, (byte)(0xE0 | (pcr >> 8)), (byte)pcr, 0xF0, 0, .. tracks]));
        var frames = new List<(long At, int Pid, byte Stream)>();
        var length = (long)(seconds * Second);
        if (video)
        {
            for (long t = 0; t < length; t += VideoStep)
            {
                frames.Add((start + t, videoPid, 0xE0));
            }
        }

        if (audio)
        {
            var from = audioStart ?? start;
            for (var t = from; t < start + length; t += AudioStep)
            {
                frames.Add((t, audioPid, 0xC0));
            }
        }

        byte v = 0, a = 0;
        foreach (var f in frames.OrderBy(f => f.At))
        {
            ms.Write(Frame(f.Pid, f.Stream, f.At, tag, f.Stream == 0xE0 ? v++ : a++));
        }

        return ms.ToArray();
    }

    private static byte[] Frame(int pid, byte stream, long pts, byte tag, byte cc)
    {
        pts &= (1L << 33) - 1;
        byte[] body = stream == 0xC0
            ? [0xFF, 0xF1, 0x4C, 0x80, 0x01, 0x7F, 0xFC, tag]  // an ADTS header: AAC-LC, 48 kHz, stereo
            : [0, 0, 0, 1, 0x09, 0xF0, 0, tag];
        byte[] pes =
        [
            0, 0, 1, stream, 0, (byte)(8 + body.Length), 0x80, 0x80, 5,
            (byte)(0x21 | ((pts >> 29) & 0x0E)), (byte)(pts >> 22), (byte)(1 | ((pts >> 14) & 0xFE)), (byte)(pts >> 7), (byte)(1 | ((pts << 1) & 0xFE)),
            .. body
        ];
        var p = new byte[188];
        Array.Fill(p, (byte)0xFF);
        p[0] = 0x47;
        p[1] = (byte)(0x40 | (pid >> 8));
        p[2] = (byte)pid;
        p[3] = (byte)(0x30 | (cc & 15));
        p[4] = (byte)(183 - pes.Length);
        p[5] = 0;
        pes.CopyTo(p, 188 - pes.Length);
        return p;
    }

    private static byte[] Table(int pid, byte[] section)
    {
        var p = new byte[188];
        Array.Fill(p, (byte)0xFF);
        p[0] = 0x47;
        p[1] = (byte)(0x40 | (pid >> 8));
        p[2] = (byte)pid;
        p[3] = 0x10;
        p[4] = 0;
        section.CopyTo(p, 5); // the plugin doesn't check the CRC
        return p;
    }

    /// <summary>Every frame in a stream; the tag is the frame's last byte (0xFF or silence's own for frames not made here).</summary>
    public static List<Pes> Read(byte[] data)
    {
        Xunit.Assert.Equal(0, data.Length % 188);
        var list = new List<Pes>();
        for (var at = 0; at < data.Length; at += 188)
        {
            var p = data.AsSpan(at, 188);
            Xunit.Assert.Equal(0x47, p[0]);
            var pid = ((p[1] & 0x1F) << 8) | p[2];
            var o = (p[3] & 0x20) != 0 ? 5 + p[4] : 4;
            if ((p[1] & 0x40) == 0 || pid is 0 or 0x1000 || o + 14 > 188 || p[o] != 0 || p[o + 1] != 0 || p[o + 2] != 1)
            {
                continue;
            }

            var pts = (((long)p[o + 9] >> 1) & 7) << 30 | (long)p[o + 10] << 22 | ((long)p[o + 11] >> 1) << 15 | (long)p[o + 12] << 7 | (long)p[o + 13] >> 1;
            list.Add(new Pes(pid, pts, p[187]));
        }

        return list;
    }

    /// <summary>The continuity counters of one track, in order.</summary>
    public static List<int> Counters(byte[] data, int pid) => Enumerable.Range(0, data.Length / 188)
        .Where(i => (((data[(i * 188) + 1] & 0x1F) << 8) | data[(i * 188) + 2]) == pid)
        .Select(i => data[(i * 188) + 3] & 15).ToList();

    internal sealed record Pes(int Pid, long Pts, byte Tag);
}

/// <summary>A web server in memory: each address has an answer, which may differ from one request to the next.</summary>
internal sealed class FakeWeb : HttpMessageHandler, IHttpClientFactory
{
    private readonly Dictionary<string, Func<int, object>> _pages = [];
    private readonly Dictionary<string, int> _asked = [];

    public List<(string Url, string? Agent, string? Extra)> Requests { get; } = [];

    /// <summary>Answers with text, bytes or a status code; <paramref name="answer"/> gets the number of the request, from 0.</summary>
    public FakeWeb On(string url, Func<int, object> answer)
    {
        _pages[url] = answer;
        return this;
    }

    public FakeWeb On(string url, object answer) => On(url, _ => answer);

    public int Asked(string url) => _asked.GetValueOrDefault(url);

    public HttpClient CreateClient(string name) => new(this, false);

    public HttpClient Client() => new(this, false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        object answer;
        lock (_pages)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add((url, One(request, "User-Agent"), One(request, "X-Extra")));
            var n = _asked.GetValueOrDefault(url);
            _asked[url] = n + 1;
            answer = _pages.TryGetValue(url, out var page) ? page(n) : HttpStatusCode.NotFound;
        }

        var response = new HttpResponseMessage(answer is HttpStatusCode code ? code : HttpStatusCode.OK) { RequestMessage = request };
        response.Content = answer switch
        {
            string s => new StringContent(s),
            byte[] b => new ByteArrayContent(b),
            _ => new StringContent(string.Empty)
        };
        return Task.FromResult(response);
    }

    private static string? One(HttpRequestMessage r, string header) =>
        r.Headers.TryGetValues(header, out var values) ? string.Join(' ', values) : null;
}

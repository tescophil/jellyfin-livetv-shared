using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>One piece of a WebVTT track: its subtitles, and how it says its clock relates to the picture's.</summary>
public sealed partial class WebVtt
{
    private WebVtt(IReadOnlyList<(double Start, double End, string Text)> cues, long? mpegTs, double local)
    {
        Cues = cues;
        MpegTs = mpegTs;
        Local = local;
    }

    /// <summary>Gets the subtitles that have words, with their times as written, in seconds.</summary>
    public IReadOnlyList<(double Start, double End, string Text)> Cues { get; }

    /// <summary>Gets the picture timestamp (90 kHz) that <see cref="Local"/> stands for, if the piece says so (X-TIMESTAMP-MAP).</summary>
    public long? MpegTs { get; }

    /// <summary>Gets the track's own time that <see cref="MpegTs"/> goes with.</summary>
    public double Local { get; }

    /// <summary>Reads a piece.</summary>
    /// <param name="text">The file.</param>
    /// <returns>What it holds, or null if it isn't WebVTT.</returns>
    public static WebVtt? Parse(string text)
    {
        text = text.TrimStart('\uFEFF', ' ', '\r', '\n').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (!text.StartsWith("WEBVTT", StringComparison.Ordinal))
        {
            return null;
        }

        long? mpegTs = null;
        var local = 0.0;
        var cues = new List<(double, double, string)>();
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("X-TIMESTAMP-MAP", StringComparison.Ordinal))
            {
                if (MpegTsRx().Match(lines[i]) is { Success: true } m && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ts))
                {
                    mpegTs = ts;
                    local = LocalRx().Match(lines[i]) is { Success: true } l && Time(l.Groups[1].Value) is { } at ? at : 0;
                }

                continue;
            }

            var timing = TimingRx().Match(lines[i]);
            if (!timing.Success || Time(timing.Groups[1].Value) is not { } start || Time(timing.Groups[2].Value) is not { } end)
            {
                continue;
            }

            var words = new List<string>();
            while (++i < lines.Length && lines[i].Trim().Length > 0)
            {
                var line = WebUtility.HtmlDecode(MarkupRx().Replace(lines[i], string.Empty)).Replace('\u00A0', ' ').Trim();
                if (line.Length > 0)
                {
                    words.Add(line);
                }
            }

            if (words.Count > 0 && end > start)
            {
                cues.Add((start, end, string.Join('\n', words)));
            }
        }

        return new WebVtt(cues, mpegTs, local);
    }

    private static double? Time(string text)
    {
        var seconds = 0.0;
        foreach (var part in text.Split(':'))
        {
            if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
            {
                return null;
            }

            seconds = (seconds * 60) + value;
        }

        return seconds;
    }

    [GeneratedRegex(@"MPEGTS:(\d+)")]
    private static partial Regex MpegTsRx();

    [GeneratedRegex(@"LOCAL:([\d:.]+)")]
    private static partial Regex LocalRx();

    [GeneratedRegex(@"^\s*([\d:]+\.\d+)\s*-->\s*([\d:]+\.\d+)")]
    private static partial Regex TimingRx();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex MarkupRx();
}

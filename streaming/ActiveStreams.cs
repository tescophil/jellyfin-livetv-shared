using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using Jellyfin.Plugin.Shared.Picture;

namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>
/// One stream the plugin is sending to Jellyfin right now, with the ffmpeg it is running (replaced when the
/// watchdog restarts ffmpeg). Dispose it when the stream stops.
/// </summary>
public sealed class ActiveStream : IDisposable
{
    private readonly object _lock = new();
    private Process? _ffmpeg;
    private int _disposed;

    internal ActiveStream(long id, string name, string region, string channelId, string key)
    {
        Id = id;
        Name = name;
        Region = region;
        ChannelId = channelId;
        Key = key;
        Started = DateTime.UtcNow;
    }

    public long Id { get; }

    public string Name { get; }

    public string Region { get; }

    public string ChannelId { get; }

    /// <summary>The channel and region, as given to <see cref="Shared.Cpu.CpuUse.Opened"/>.</summary>
    public string Key { get; }

    public DateTime Started { get; }

    /// <summary>
    /// When the idle guard last found no one watching this channel and nothing recording it, or null while it is in
    /// use. The guard stops the stream once this is older than the plugin allows.
    /// </summary>
    public DateTime? IdleSince { get; set; }

    /// <summary>Reads the picture size from what the service sends.</summary>
    internal PictureScan Scan { get; } = new();

    /// <summary>The picture the service sends now, before anything is done to it; null until it is known.</summary>
    public StreamPicture? Picture => Scan.Last;

    /// <summary>Called by the remuxer when it starts (or stops, with null) an ffmpeg for this stream.</summary>
    public void SetFfmpeg(Process? ffmpeg)
    {
        lock (_lock)
        {
            _ffmpeg = ffmpeg;
        }
    }

    /// <summary>The ffmpeg's process id, or null when none runs.</summary>
    public int? FfmpegPid()
    {
        lock (_lock)
        {
            try
            {
                return _ffmpeg == null || _ffmpeg.HasExited ? null : _ffmpeg.Id;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                return null;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ActiveStreams.Remove(Id);
        }
    }
}

/// <summary>The streams running right now, for the "streams active" display on the settings page.</summary>
public static class ActiveStreams
{
    private static readonly ConcurrentDictionary<long, ActiveStream> Streams = new();
    private static long _nextId;

    /// <summary>Records a stream as running; dispose the result when it stops.</summary>
    public static ActiveStream Start(string name, string region, string channelId, string key)
    {
        var id = Interlocked.Increment(ref _nextId);
        var stream = new ActiveStream(id, name, region, channelId, key);
        Streams[id] = stream;
        return stream;
    }

    internal static void Remove(long id) => Streams.TryRemove(id, out _);

    /// <summary>Whether any stream is running.</summary>
    public static bool Any => !Streams.IsEmpty;

    /// <summary>The running streams, oldest first.</summary>
    public static IReadOnlyList<ActiveStream> List() => Streams.Values.OrderBy(s => s.Started).ToList();
}

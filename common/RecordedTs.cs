using System.Buffers.Binary;
using System.Text;

namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>What the start and the end of a recorded MPEG-TS file say about when it starts and ends. Either can be in the middle of a packet.</summary>
public sealed class RecordedTs
{
    /// <summary>Where MPEG-TS timestamps start again, in seconds.</summary>
    public const double Wrap = (1L << 33) / 90000.0;

    private const int PacketSize = 188;
    private const int TailBytes = 2 * 1024 * 1024;
    private byte[] _bytes = [];
    private double? _picture;
    private double? _sound;

    private RecordedTs()
    {
    }

    /// <summary>Gets how much was read.</summary>
    public int Length => _bytes.Length;

    /// <summary>Gets a value indicating whether both a picture and sound were found.</summary>
    public bool Complete => _picture != null && _sound != null;

    /// <summary>Gets the first timestamp in seconds, of the picture or the sound, whichever is earlier.</summary>
    public double? Start => _picture is { } p && _sound is { } s ? Math.Min(p, Near(s, p)) : _picture ?? _sound;

    /// <summary>Reads the start of a file.</summary>
    /// <param name="bytes">The start.</param>
    /// <returns>What it says.</returns>
    public static RecordedTs Read(ReadOnlySpan<byte> bytes)
    {
        var head = new RecordedTs { _bytes = bytes.ToArray() };
        for (var at = Sync(bytes); at >= 0 && at + PacketSize <= bytes.Length && !head.Complete; at += PacketSize)
        {
            if (Timestamp(bytes.Slice(at, PacketSize)) is { } found)
            {
                if (found.Picture)
                {
                    head._picture ??= found.Seconds;
                }
                else
                {
                    head._sound ??= found.Seconds;
                }
            }
        }

        return head;
    }

    /// <summary>Finds when a file ends.</summary>
    /// <param name="path">The file.</param>
    /// <param name="start">When it starts, in seconds.</param>
    /// <returns>Its last timestamp, or null if it can't be read.</returns>
    public static double? End(string path, double start)
    {
        byte[] bytes;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file.Seek(-Math.Min(file.Length, TailBytes), SeekOrigin.End);
            bytes = new byte[Math.Min(file.Length, TailBytes)];
            file.ReadAtLeast(bytes, bytes.Length, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        double? last = null;
        for (var at = Sync(bytes); at >= 0 && at + PacketSize <= bytes.Length; at += PacketSize)
        {
            if (Timestamp(bytes.AsSpan(at, PacketSize)) is { } found)
            {
                // The file runs on from its start, across the point where timestamps start again.
                var after = (found.Seconds - start) % Wrap;
                var seconds = start + (after < -1 ? after + Wrap : after);
                last = last is { } l ? Math.Max(l, seconds) : seconds;
            }
        }

        return last;
    }

    /// <summary>Gives a timestamp the turn of the 33-bit clock that puts it nearest to another time.</summary>
    /// <param name="timestamp">The timestamp in seconds.</param>
    /// <param name="time">The other time.</param>
    /// <returns>The timestamp, whole turns later or earlier.</returns>
    public static double Near(double timestamp, double time) => timestamp + (Math.Round((time - timestamp) / Wrap) * Wrap);

    /// <summary>Whether some text is in it.</summary>
    /// <param name="text">The text, ASCII.</param>
    /// <returns>Whether it is.</returns>
    public bool Contains(string text) => _bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(text)) >= 0;

    private static int Sync(ReadOnlySpan<byte> bytes)
    {
        for (var at = 0; at < PacketSize && at + (PacketSize * 3) < bytes.Length; at++)
        {
            if (bytes[at] == 0x47 && bytes[at + PacketSize] == 0x47 && bytes[at + (PacketSize * 2)] == 0x47 && bytes[at + (PacketSize * 3)] == 0x47)
            {
                return at;
            }
        }

        return -1;
    }

    private static (bool Picture, double Seconds)? Timestamp(ReadOnlySpan<byte> packet)
    {
        if (packet[0] != 0x47 || (packet[1] & 0x40) == 0 || (packet[3] & 0x10) == 0)
        {
            return null;
        }

        var at = 4 + ((packet[3] & 0x20) != 0 ? 1 + packet[4] : 0);
        if (at + 14 > packet.Length || BinaryPrimitives.ReadUInt32BigEndian(packet[at..]) is not (>= 0x1C0 and <= 0x1EF) || (packet[at + 7] & 0x80) == 0)
        {
            return null;
        }

        var p = packet[(at + 9)..];
        var pts = ((long)(p[0] & 0x0E) << 29) | ((long)p[1] << 22) | ((long)(p[2] & 0xFE) << 14) | ((long)p[3] << 7) | ((long)p[4] >> 1);
        return (packet[at + 3] >= 0xE0, pts / 90000.0);
    }
}

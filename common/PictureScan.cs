// PictureScan.cs - shared by tescophil's Jellyfin Live TV plugins (Stream Monitor has a copy of its own).
//
// The picture size of a stream as it is now, read from the stream itself. Jellyfin's own details of a channel can't be used:
// it takes them from the first seconds somebody ever watched and keeps them for a month, and channels switch size between
// programmes and adverts.

using System.Globalization;

namespace Jellyfin.Plugin.Shared.Picture;

/// <summary>A stream's picture.</summary>
/// <param name="Codec">h264, hevc or mpeg2video, as Jellyfin calls them.</param>
/// <param name="Width">Its width.</param>
/// <param name="Height">Its height.</param>
/// <param name="Interlaced">Whether it is sent as half pictures.</param>
public sealed record StreamPicture(string Codec, int Width, int Height, bool Interlaced = false)
{
    /// <summary>The size the way it is usually named, such as 1080p. A wide film without its black bars counts as its full size.</summary>
    public string Label => NameOf(Width, Height, Interlaced);

    /// <summary>The codec and the exact size.</summary>
    public string Detail => string.Create(CultureInfo.InvariantCulture, $"{Codec} {Width}×{Height}");

    /// <summary>The usual name of a size.</summary>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="interlaced">Whether it is sent as half pictures.</param>
    /// <returns>Such as 1080p or 576i.</returns>
    public static string NameOf(int width, int height, bool interlaced = false)
    {
        var lines = height;
        foreach (var (w, h) in new[] { (3840, 2160), (2560, 1440), (1920, 1080), (1280, 720) })
        {
            if (width == w && height < h)
            {
                lines = h;
            }
        }

        return lines.ToString(CultureInfo.InvariantCulture) + (interlaced ? "i" : "p");
    }
}

/// <summary>Finds the picture size in an MPEG-TS stream. It is repeated at every point a player can start from.</summary>
public sealed class PictureScan
{
    private const int PacketSize = 188;

    /// <summary>The size is within the first bytes of a picture, after at most a few other headers.</summary>
    private const int Enough = 1500;

    private readonly byte[] _carry = new byte[PacketSize];
    private readonly byte[] _start = new byte[Enough + PacketSize];
    private int _carried;
    private int _collected;
    private bool _looked;
    private int _pid = -1;
    private StreamPicture? _last;

    /// <summary>The picture last seen, or null when none has been yet.</summary>
    public StreamPicture? Last => Volatile.Read(ref _last);

    /// <summary>Takes the next piece of the stream; it can start and end anywhere.</summary>
    /// <param name="data">The piece.</param>
    public void Feed(ReadOnlySpan<byte> data)
    {
        if (_carried > 0)
        {
            var need = Math.Min(PacketSize - _carried, data.Length);
            data[..need].CopyTo(_carry.AsSpan(_carried));
            _carried += need;
            data = data[need..];
            if (_carried < PacketSize)
            {
                return;
            }

            _carried = 0;
            Packet(_carry);
        }

        while (data.Length >= PacketSize)
        {
            if (data[0] != 0x47 || (data.Length > PacketSize && data[PacketSize] != 0x47))
            {
                // Not at the start of a packet: look for the next one.
                data = data[1..];
                var next = data.IndexOf((byte)0x47);
                data = next < 0 ? [] : data[next..];
                continue;
            }

            Packet(data[..PacketSize]);
            data = data[PacketSize..];
        }

        data.CopyTo(_carry);
        _carried = data.Length;
    }

    private void Packet(ReadOnlySpan<byte> p)
    {
        var pid = ((p[1] & 0x1F) << 8) | p[2];
        var starts = (p[1] & 0x40) != 0;
        if (p[0] != 0x47 || (pid != _pid && !starts))
        {
            return;
        }

        var at = (p[3] & 0x20) != 0 ? 5 + p[4] : 4;
        if ((p[3] & 0x10) == 0 || at >= PacketSize)
        {
            return;
        }

        var payload = p[at..];
        if (starts)
        {
            // A picture starts: 00 00 01 and a video stream's number.
            if (payload.Length < 9 || payload[0] != 0 || payload[1] != 0 || payload[2] != 1 || (payload[3] & 0xF0) != 0xE0)
            {
                return;
            }

            Look();
            _looked = false;
            _collected = 0;
            _pid = pid;
            payload = payload[Math.Min(payload.Length, 9 + payload[8])..];
        }
        else if (_looked)
        {
            return;
        }

        payload.CopyTo(_start.AsSpan(_collected));
        _collected += payload.Length;
        if (_collected >= Enough)
        {
            Look();
        }
    }

    /// <summary>Looks for the size in the start of a picture.</summary>
    private void Look()
    {
        if (_looked || _collected == 0)
        {
            return;
        }

        _looked = true;

        try
        {
            if (Find(_start.AsSpan(0, _collected)) is { Width: > 0, Height: > 0 } found && found != _last)
            {
                Volatile.Write(ref _last, found);
            }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            // Cut short or damaged: the next one will do.
        }
    }

    private static StreamPicture? Find(ReadOnlySpan<byte> s)
    {
        var first = true;
        for (var i = 0; i + 8 < s.Length; i++)
        {
            if (s[i] != 0 || s[i + 1] != 0 || s[i + 2] != 1)
            {
                continue;
            }

            var unit = s[(i + 3)..];
            if (first && unit[0] is 0xB3 or 0xB8 or 0x00)
            {
                // MPEG-2 says it in the open, and its other parts would look like the others' headers.
                return unit[0] == 0xB3 ? new StreamPicture("mpeg2video", (unit[1] << 4) | (unit[2] >> 4), ((unit[2] & 15) << 8) | unit[3]) : null;
            }

            first = false;
            if ((unit[0] & 0x9F) == 7)
            {
                return H264(new Bits(unit[1..]));
            }

            if (unit[0] == 0x42 && unit[1] == 1)
            {
                return Hevc(new Bits(unit[2..]));
            }

            i += 2;
        }

        return null;
    }

    private static StreamPicture H264(Bits b)
    {
        var profile = b.Read(8);
        b.Skip(16);
        b.Number();
        var chroma = 1;
        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            chroma = b.Number();
            if (chroma == 3)
            {
                b.Skip(1);
            }

            b.Number();
            b.Number();
            b.Skip(1);
            if (b.Read(1) == 1)
            {
                for (var list = 0; list < (chroma == 3 ? 12 : 8); list++)
                {
                    if (b.Read(1) == 0)
                    {
                        continue;
                    }

                    for (int j = 0, last = 8, next = 8; j < (list < 6 ? 16 : 64); j++)
                    {
                        if (next != 0)
                        {
                            next = (last + b.Signed() + 256) % 256;
                        }

                        last = next == 0 ? last : next;
                    }
                }
            }
        }

        b.Number();
        var order = b.Number();
        if (order == 0)
        {
            b.Number();
        }
        else if (order == 1)
        {
            b.Skip(1);
            b.Number();
            b.Number();
            for (var n = b.Number(); n > 0; n--)
            {
                b.Number();
            }
        }

        b.Number();
        b.Skip(1);
        var width = (b.Number() + 1) * 16;
        var units = b.Number() + 1;
        var whole = b.Read(1);
        if (whole == 0)
        {
            b.Skip(1);
        }

        var height = units * 16 * (2 - whole);
        b.Skip(1);
        if (b.Read(1) == 1)
        {
            int x = chroma is 1 or 2 ? 2 : 1, y = (chroma == 1 ? 2 : 1) * (2 - whole);
            width -= x * (b.Number() + b.Number());
            height -= y * (b.Number() + b.Number());
        }

        return new StreamPicture("h264", width, height, whole == 0);
    }

    private static StreamPicture Hevc(Bits b)
    {
        b.Skip(4);
        var layers = b.Read(3);
        b.Skip(1 + 88 + 8);
        var (profiles, levels) = (new int[8], new int[8]);
        for (var i = 0; i < layers; i++)
        {
            (profiles[i], levels[i]) = (b.Read(1), b.Read(1));
        }

        for (var i = layers; layers > 0 && i < 8; i++)
        {
            b.Skip(2);
        }

        for (var i = 0; i < layers; i++)
        {
            b.Skip((profiles[i] * 88) + (levels[i] * 8));
        }

        b.Number();
        var chroma = b.Number();
        if (chroma == 3)
        {
            b.Skip(1);
        }

        var width = b.Number();
        var height = b.Number();
        if (b.Read(1) == 1)
        {
            width -= (chroma is 1 or 2 ? 2 : 1) * (b.Number() + b.Number());
            height -= (chroma == 1 ? 2 : 1) * (b.Number() + b.Number());
        }

        return new StreamPicture("hevc", width, height);
    }

    /// <summary>Reads bits, leaving out the 3 that is put after two zero bytes so they can't look like a header.</summary>
    private sealed class Bits
    {
        private readonly byte[] _data;
        private int _at;

        public Bits(ReadOnlySpan<byte> data)
        {
            var plain = new List<byte>(data.Length);
            var zeros = 0;
            foreach (var b in data)
            {
                if (zeros >= 2 && b == 3)
                {
                    zeros = 0;
                    continue;
                }

                zeros = b == 0 ? zeros + 1 : 0;
                plain.Add(b);
            }

            _data = [.. plain];
        }

        public void Skip(int bits) => _at += bits;

        public int Read(int bits)
        {
            var value = 0;
            for (; bits > 0; bits--, _at++)
            {
                value = (value << 1) | ((_data[_at >> 3] >> (7 - (_at & 7))) & 1);
            }

            return value;
        }

        /// <summary>A number of any length: as many zeros before it as it has bits after its first.</summary>
        public int Number()
        {
            var zeros = 0;
            while (Read(1) == 0)
            {
                if (++zeros > 31)
                {
                    throw new ArgumentOutOfRangeException(nameof(zeros));
                }
            }

            return (1 << zeros) - 1 + Read(zeros);
        }

        public int Signed()
        {
            var n = Number();
            return (n & 1) == 1 ? (n + 1) / 2 : -(n / 2);
        }
    }
}

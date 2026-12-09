using System.IO;

namespace LightMediaPlayer;

// Use the random-access marks and 90 kHz presentation timestamps already in the TS.
// Files without a single, usable video timeline keep LibVLC's normal time seeking.
internal sealed class TransportStreamIndex
{
    private readonly List<long> _times = [];
    private int _videoPid = -1;
    private long _origin;
    private long _lastVideoTime;

    public static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".ts" or ".mts" or ".m2ts" or ".m2t" or ".tp" or ".tpr";

    public static TransportStreamIndex? Read(string path, CancellationToken cancel)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            4096, FileOptions.SequentialScan);
        var length = file.Length;
        Span<byte> header = stackalloc byte[1024];
        if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length) return null;
        foreach (var stride in new[] { 188, 192, 204 })
        {
            var prefix = stride == 192 ? 4 : 0;
            if (header[prefix] != 0x47 || header[prefix + stride] != 0x47 || header[prefix + 2 * stride] != 0x47) continue;
            file.Position = 0;
            var index = new TransportStreamIndex();
            var buffer = new byte[stride * 1024];
            for (long remaining = length; remaining > 0;)
            {
                cancel.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, remaining);
                if (count % stride != 0 || file.ReadAtLeast(buffer, count, throwOnEndOfStream: false) != count) return null;
                for (int i = 0; i < count; i += stride)
                    if (!index.ReadPacket(buffer.AsSpan(i + prefix, 188))) return null;
                remaining -= count;
            }
            return index._times.Count >= 2 && file.Length == length ? index : null;
        }
        return null;
    }

    private bool ReadPacket(ReadOnlySpan<byte> packet)
    {
        if (packet[0] != 0x47) return false;
        if ((packet[1] & 0xC0) != 0x40 || (packet[3] & 0xD0) != 0x10) return true;
        bool adaptation = (packet[3] & 0x20) != 0;
        int start = adaptation ? 5 + packet[4] : 4;
        if (start + 14 > packet.Length) return true;
        var pes = packet[start..];
        if (pes[0] != 0 || pes[1] != 0 || pes[2] != 1 || (pes[3] & 0xF0) != 0xE0) return true;
        int pid = (packet[1] & 0x1F) << 8 | packet[2];
        if (_videoPid >= 0 && _videoPid != pid) return false;
        if ((pes[6] & 0xC0) != 0x80 || (pes[7] & 0x80) == 0 || pes[8] < 5) return true;
        if ((pes[9] & pes[11] & pes[13] & 1) == 0) return false;
        long pts = ((long)(pes[9] & 14) << 29) | (uint)(pes[10] << 22 | (pes[11] & 0xFE) << 14 | pes[12] << 7 | pes[13] >> 1);
        if (_videoPid < 0) { _origin = pts; _videoPid = pid; }
        // PTS wraps at 33 bits. B-frames can also precede the first picture.
        long ticks = (pts - _origin + (1L << 32)) & ((1L << 33) - 1);
        long time = (ticks - (1L << 32) + 45) / 90;
        _lastVideoTime = Math.Max(_lastVideoTime, time);
        if (!adaptation || packet[4] == 0 || (packet[5] & 0x40) == 0 || time < 0) return true;
        if (_times.Count != 0 && time <= _times[^1]) return false;
        _times.Add(time);
        return true;
    }

    public long SeekTime(long requested, long before, long duration)
    {
        if (requested <= _times[0] || requested >= _times[^1] || Math.Abs(duration - _lastVideoTime) > 2000) return requested;
        int i = _times.BinarySearch(requested);
        if (i >= 0) return requested;
        int next = ~i;
        long left = _times[next - 1], right = _times[next];
        long earlier = requested - left, later = right - requested;
        long closest = earlier == later ? (requested < before ? left : right) : (earlier < later ? left : right);
        // Keep small keyboard steps moving and avoid large jumps across sparse marks.
        return Math.Abs(closest - requested) <= 1500 && Math.Sign(closest - before) == Math.Sign(requested - before)
            ? closest : requested;
    }
}

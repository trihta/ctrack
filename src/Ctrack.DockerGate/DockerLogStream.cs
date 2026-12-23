using System.Buffers.Binary;
using System.Text;

namespace Ctrack.DockerGate;

/// <summary>
/// Docker's log format. Without a terminal, stdout and stderr arrive mixed in frames: 8 bytes (which stream, three zeros, the
/// length) and then that many bytes. With a terminal it is plain text. A long line comes in several frames, each with a time.
/// </summary>
public static class DockerLogStream
{
    /// <summary>What is kept of one line; the rest is skipped, not collected.</summary>
    public const int MaxLine = 4000;

    /// <summary>Calls <paramref name="line"/> for each line. False when there was more than <paramref name="maxBytes"/>.</summary>
    public static async Task<bool> ReadAsync(Stream stream, bool tty, long maxBytes, Action<string> line, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var total = 0L;
        if (tty)
        {
            var text = new Lines(line);
            int n;
            while ((n = await stream.ReadAsync(buffer, ct)) > 0)
            {
                text.Add(buffer.AsSpan(0, n));
                if ((total += n) > maxBytes) return false;
            }
            text.End();
            return true;
        }

        var header = new byte[8];
        var streams = new[] { new Lines(line), new Lines(line), new Lines(line) };
        while (await stream.ReadAtLeastAsync(header, 8, throwOnEndOfStream: false, ct) == 8)
        {
            if (header[0] > 2 || header[1] != 0 || header[2] != 0 || header[3] != 0) throw new InvalidDataException("Not Docker's log format");
            var target = streams[header[0]];
            target.NewFrame();
            var left = (long)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
            total += 8;
            while (left > 0)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct);
                if (n == 0) break;
                target.Add(buffer.AsSpan(0, n));
                left -= n;
                if ((total += n) > maxBytes) return false;
            }
        }
        foreach (var s in streams) s.End();
        return true;
    }

    /// <summary>Puts one stream's bytes together to lines.</summary>
    private sealed class Lines(Action<string> line)
    {
        private readonly MemoryStream _bytes = new();
        private int _skip;

        /// <summary>A frame that goes on with an unfinished line starts with the time again: 30 characters and a space.</summary>
        public void NewFrame() => _skip = _bytes.Length > 0 ? 31 : 0;

        public void Add(ReadOnlySpan<byte> data)
        {
            if (_skip > 0)
            {
                var n = Math.Min(_skip, data.Length);
                var space = data[..n].IndexOf((byte)' ');
                _skip = space < 0 ? _skip - n : 0;
                data = data[(space < 0 ? n : space + 1)..];
            }
            while (true)
            {
                var end = data.IndexOf((byte)'\n');
                var part = end < 0 ? data : data[..end];
                var room = MaxLine + 40 - (int)_bytes.Length;
                _bytes.Write(part.Length > room ? part[..Math.Max(0, room)] : part);
                if (end < 0) return;
                End();
                data = data[(end + 1)..];
            }
        }

        public void End()
        {
            if (_bytes.Length > 0) line(Encoding.UTF8.GetString(_bytes.GetBuffer(), 0, (int)_bytes.Length));
            _bytes.SetLength(0);
        }
    }
}

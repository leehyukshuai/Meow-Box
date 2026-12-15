using System.Text;

namespace MeowBox.Core.Services;

public static class IpcPipeFraming
{
    public const int DefaultMaxFrameBytes = 256 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static Task<string?> ReadLineBoundedAsync(Stream stream, int maxBytes = DefaultMaxFrameBytes,
        CancellationToken cancellationToken = default) =>
        new Reader(stream, maxBytes).ReadAsync(cancellationToken);

    // One reader per streaming connection. Only payload bytes count toward the limit.
    public sealed class Reader(Stream stream, int maxBytes = DefaultMaxFrameBytes)
    {
        private readonly byte[] _chunk = new byte[4096];
        private int _offset;
        private int _count;

        public async Task<string?> ReadAsync(CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
            using var frame = new MemoryStream();
            while (true)
            {
                if (_offset == _count)
                {
                    _count = await stream.ReadAsync(_chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                    _offset = 0;
                    if (_count == 0)
                    {
                        if (frame.Length == 0)
                        {
                            return null;
                        }

                        throw new InvalidDataException("Unterminated IPC frame.");
                    }
                }

                var lf = Array.IndexOf(_chunk, (byte)'\n', _offset, _count - _offset);
                var end = lf < 0 ? _count : lf;
                var length = frame.Length + end - _offset;
                if (length > maxBytes + 1L ||
                    (length > maxBytes && end > _offset && _chunk[end - 1] != '\r'))
                {
                    throw new InvalidDataException("IPC frame exceeds the byte limit.");
                }

                frame.Write(_chunk, _offset, end - _offset);
                _offset = end;
                if (lf < 0)
                {
                    continue;
                }

                _offset++;
                var bytes = frame.GetBuffer();
                var size = (int)frame.Length;
                if (size > 0 && bytes[size - 1] == '\r')
                {
                    size--;
                }

                var start = size >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
                return Utf8.GetString(bytes, start, size - start);
            }
        }
    }

    public static async Task WriteLineAsync(Stream stream, string line,
        CancellationToken cancellationToken = default, int maxBytes = DefaultMaxFrameBytes)
    {
        var byteCount = Utf8.GetByteCount(line);
        if (byteCount > maxBytes || line.Contains('\n') || line.EndsWith('\r'))
        {
            throw new InvalidDataException("Invalid IPC frame.");
        }

        var payload = new byte[byteCount + 1];
        Utf8.GetBytes(line, 0, line.Length, payload, 0);
        payload[byteCount] = (byte)'\n';
        await stream.WriteAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

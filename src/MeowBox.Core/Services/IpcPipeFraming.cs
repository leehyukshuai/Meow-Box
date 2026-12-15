using System.Text;

namespace MeowBox.Core.Services;

public static class IpcPipeFraming
{
    public const int DefaultMaxFrameBytes = 256 * 1024;
    private const int ReadChunkSize = 4096;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<string?> ReadLineBoundedAsync(
        Stream stream,
        int maxBytes = DefaultMaxFrameBytes,
        CancellationToken cancellationToken = default)
    {
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        using var buffer = new MemoryStream(Math.Min(maxBytes, ReadChunkSize));
        var chunk = new byte[Math.Min(ReadChunkSize, maxBytes + 1)];

        while (true)
        {
            var remainingAllowed = maxBytes - (int)buffer.Length;
            // Read up to remainingAllowed + 1 bytes so we can detect a newline right at maxBytes or overflow immediately.
            var toRead = Math.Min(chunk.Length, remainingAllowed + 1);
            var bytesRead = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                if (buffer.Length == 0)
                {
                    return null;
                }

                break;
            }

            var newlineIndex = Array.IndexOf(chunk, (byte)'\n', 0, bytesRead);
            if (newlineIndex >= 0)
            {
                if (buffer.Length + newlineIndex > maxBytes)
                {
                    throw new InvalidDataException($"IPC frame exceeded maximum allowed size of {maxBytes} bytes.");
                }

                if (newlineIndex > 0)
                {
                    buffer.Write(chunk, 0, newlineIndex);
                }

                break;
            }

            if (buffer.Length + bytesRead > maxBytes)
            {
                throw new InvalidDataException($"IPC frame exceeded maximum allowed size of {maxBytes} bytes.");
            }

            buffer.Write(chunk, 0, bytesRead);
        }

        var length = (int)buffer.Length;
        var rawBytes = buffer.GetBuffer();
        if (length > 0 && rawBytes[length - 1] == (byte)'\r')
        {
            length--;
        }

        if (length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
        {
            return Utf8NoBom.GetString(rawBytes, 3, length - 3);
        }

        return Utf8NoBom.GetString(rawBytes, 0, length);
    }

    public static async Task WriteLineAsync(
        Stream stream,
        string line,
        CancellationToken cancellationToken = default)
    {
        var byteCount = Utf8NoBom.GetByteCount(line);
        var payload = new byte[byteCount + 1];
        Utf8NoBom.GetBytes(line, 0, line.Length, payload, 0);
        payload[byteCount] = (byte)'\n';

        await stream.WriteAsync(payload.AsMemory(0, payload.Length), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

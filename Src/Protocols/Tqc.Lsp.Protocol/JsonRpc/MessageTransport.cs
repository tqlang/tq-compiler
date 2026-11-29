using System.Text;

namespace Tqc.Lsp.Protocol.JsonRpc;

/// <summary>
/// Reads and writes the messages of the base protocol: a header block (`Content-Length: N`, ends with an empty line) followed
/// by N bytes of JSON in UTF-8.
/// </summary>
public sealed class MessageTransport
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public MessageTransport(Stream input, Stream output)
    {
        _input = new BufferedStream(input);
        _output = output;
    }

    /// <summary>The body of the next message, or null when the input ends.</summary>
    public async Task<byte[]?> ReadAsync(CancellationToken cancellation)
    {
        var length = -1;

        while (true)
        {
            var line = await ReadHeaderLineAsync(cancellation);
            if (line == null) return null;
            if (line.Length == 0)
            {
                if (length >= 0) break;
                continue; // an empty line with no header before it
            }

            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            if (line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line[(colon + 1)..].Trim(), out var value))
                length = value;
            // Content-Type is the only other header, and it is always utf-8.
        }

        var body = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = await _input.ReadAsync(body.AsMemory(read, length - read), cancellation);
            if (count == 0) return null;
            read += count;
        }
        return body;
    }

    public async Task WriteAsync(byte[] body, CancellationToken cancellation = default)
    {
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");

        await _writeLock.WaitAsync(cancellation);
        try
        {
            await _output.WriteAsync(header, cancellation);
            await _output.WriteAsync(body, cancellation);
            await _output.FlushAsync(cancellation);
        }
        finally { _writeLock.Release(); }
    }

    private async Task<string?> ReadHeaderLineAsync(CancellationToken cancellation)
    {
        var bytes = new List<byte>();
        var single = new byte[1];

        while (true)
        {
            if (await _input.ReadAsync(single, cancellation) == 0) return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());
            if (single[0] == '\n') break;
            if (single[0] != '\r') bytes.Add(single[0]);
        }
        return Encoding.ASCII.GetString(bytes.ToArray());
    }
}

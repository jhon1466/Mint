using System.Buffers.Binary;

namespace Mint.Protocol.Gate;

/// <summary>Gate TCP framing: u32 little-endian length (not counting itself) followed by the message.</summary>
public static class GateFrame
{
    public const int MaxMessageSize = 16 << 20;

    /// <summary>Reads one framed message, or null when the peer closed the connection cleanly.</summary>
    public static async Task<byte[]?> ReadAsync(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[4];
        if (!await ReadExactlyOrEofAsync(stream, header, ct)) return null;
        int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length <= 0 || length > MaxMessageSize) throw new InvalidDataException($"invalid gate frame length {length}");
        var body = new byte[length];
        if (!await ReadExactlyOrEofAsync(stream, body, ct)) throw new EndOfStreamException("connection closed inside a frame");
        return body;
    }

    public static async Task WriteAsync(Stream stream, byte[] message, CancellationToken ct = default)
    {
        var frame = new byte[4 + message.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)message.Length);
        message.CopyTo(frame, 4);
        await stream.WriteAsync(frame, ct);
    }

    static async Task<bool> ReadExactlyOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0) return read == 0 ? false : throw new EndOfStreamException();
            read += n;
        }
        return true;
    }
}

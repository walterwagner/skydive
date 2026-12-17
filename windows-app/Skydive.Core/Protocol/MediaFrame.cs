using System.Buffers.Binary;

namespace Skydive.Core.Protocol;

public enum MediaKind : byte
{
    ScreenFrame = 1, // JPEG (client -> brain)
    AudioIn = 2,     // PCM16 24 kHz mono little-endian (client -> brain)
    VoiceOut = 3     // PCM16 24 kHz mono little-endian (brain -> client)
}

/// <summary>
/// Binary WebSocket frame matching protocol/freefall-protocol.v1.json x-media (>BdI, 13 bytes).
/// </summary>
public readonly record struct MediaFrame(MediaKind Kind, double Timestamp, uint Seq, ReadOnlyMemory<byte> Payload)
{
    public const int HeaderBytes = 13;

    public static byte[] Encode(MediaKind kind, double timestamp, uint seq, ReadOnlySpan<byte> payload)
    {
        var buffer = new byte[HeaderBytes + payload.Length];
        buffer[0] = (byte)kind;
        BinaryPrimitives.WriteDoubleBigEndian(buffer.AsSpan(1, 8), timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(9, 4), seq);
        payload.CopyTo(buffer.AsSpan(HeaderBytes));
        return buffer;
    }

    public static bool TryDecode(ReadOnlyMemory<byte> raw, out MediaFrame frame)
    {
        if (raw.Length < HeaderBytes)
        {
            frame = default;
            return false;
        }
        var span = raw.Span;
        var kind = (MediaKind)span[0];
        if (kind is not (MediaKind.ScreenFrame or MediaKind.AudioIn or MediaKind.VoiceOut))
        {
            frame = default;
            return false;
        }
        var ts = BinaryPrimitives.ReadDoubleBigEndian(span.Slice(1, 8));
        var seq = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(9, 4));
        frame = new MediaFrame(kind, ts, seq, raw[HeaderBytes..]);
        return true;
    }
}

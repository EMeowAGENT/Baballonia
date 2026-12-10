using System.Buffers.Binary;
using System.Text;

namespace PaperTracker.Protocol;

public sealed record PaperUsbFrame(byte[] Jpeg, string Metadata);

/// <summary>
/// Incremental CDC stream parser, verified on H3-T1 / H4-T2 / H4-T3 firmware 23.
/// Unlike UDP, serial reads can split or combine any part of a frame.
/// </summary>
public sealed class PaperUsbParser
{
    public const int HeaderSize = 34;
    public const int MaxPayloadSize = 1024 * 1024;
    private const int FooterSize = 16;
    private static ReadOnlySpan<byte> Magic =>
        [0xde, 0xad, 0xbe, 0xef, 0xca, 0xfe, 0xba, 0xbe, 0x12, 0x34, 0x56, 0x78, 0x87, 0x65, 0x43, 0x21];
    private static ReadOnlySpan<byte> Footer =>
        [0xff, 0x00, 0xff, 0x00, 0xaa, 0x55, 0xaa, 0x55, 0x11, 0x22, 0x33, 0x44, 0xee, 0xdd, 0xcc, 0xbb];

    private readonly byte[] _buffer = new byte[HeaderSize + MaxPayloadSize + FooterSize];
    private int _count;

    public int BufferedBytes => _count;
    public long RejectedFrames { get; private set; }

    public void Reset() => _count = 0;

    public void Feed(ReadOnlySpan<byte> data, Action<PaperUsbFrame> onFrame)
    {
        while (!data.IsEmpty)
        {
            int copy = Math.Min(data.Length, _buffer.Length - _count);
            data[..copy].CopyTo(_buffer.AsSpan(_count));
            _count += copy;
            data = data[copy..];
            Parse(onFrame);
        }
    }

    private void Parse(Action<PaperUsbFrame> onFrame)
    {
        int consumed = 0;
        while (_count - consumed >= Magic.Length)
        {
            var remaining = _buffer.AsSpan(consumed, _count - consumed);
            int start = remaining.IndexOf(Magic);
            if (start < 0)
            {
                // Retain a possible partial magic at the end of the current read.
                consumed = _count - (Magic.Length - 1);
                break;
            }

            consumed += start;
            remaining = _buffer.AsSpan(consumed, _count - consumed);
            if (remaining.Length < HeaderSize)
                break;

            uint payloadSize = BinaryPrimitives.ReadUInt32LittleEndian(remaining[22..]);
            if (payloadSize is < 12 or > MaxPayloadSize)
            {
                RejectedFrames++;
                consumed++;
                continue;
            }

            int total = HeaderSize + (int)payloadSize + FooterSize;
            if (remaining.Length < total)
                break;

            if (!remaining.Slice(HeaderSize + (int)payloadSize, FooterSize).SequenceEqual(Footer) ||
                !TryReadPayload(remaining.Slice(HeaderSize, (int)payloadSize), out var frame))
            {
                RejectedFrames++;
                consumed++;
                continue;
            }

            consumed += total;
            onFrame(frame!);
        }

        if (consumed > 0)
        {
            _buffer.AsSpan(consumed, _count - consumed).CopyTo(_buffer);
            _count -= consumed;
        }
    }

    private static bool TryReadPayload(ReadOnlySpan<byte> payload, out PaperUsbFrame? frame)
    {
        frame = null;
        if (!payload[..4].SequenceEqual("FTV2"u8))
            return false;

        uint metadataSize = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]);
        uint jpegSize = BinaryPrimitives.ReadUInt32LittleEndian(payload[8..]);
        if (metadataSize > 16 * 1024 || jpegSize < 4 ||
            12L + metadataSize + jpegSize != payload.Length)
            return false;

        var jpeg = payload[(12 + (int)metadataSize)..];
        if (jpeg[0] != 0xff || jpeg[1] != 0xd8 || jpeg[^2] != 0xff || jpeg[^1] != 0xd9)
            return false;

        frame = new PaperUsbFrame(jpeg.ToArray(), Encoding.UTF8.GetString(payload.Slice(12, (int)metadataSize)));
        return true;
    }
}

using System.Buffers;
using System.Buffers.Binary;

namespace VSDirector.Data;

// V3 position pages share the sample time index. Each column is contiguous
// and little-endian, with no per-row padding or conversion of double values.
internal static class ReplayPositionColumns
{
    internal const int BytesPerPosition = 3 * sizeof(double) + sizeof(int);

    internal static long Write(Stream output, DirectorReplayActorSample[] poses)
    {
        int length = checked(poses.Length * BytesPerPosition);
        int stride = poses.Length * sizeof(double);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Span<byte> bytes = buffer.AsSpan(0, length);
            for (int i = 0; i < poses.Length; i++)
            {
                DirectorReplayActorSample pose = poses[i];
                int offset = i * sizeof(double);
                BinaryPrimitives.WriteDoubleLittleEndian(bytes[offset..], pose.X);
                BinaryPrimitives.WriteDoubleLittleEndian(bytes[(stride + offset)..], pose.Y);
                BinaryPrimitives.WriteDoubleLittleEndian(bytes[(2 * stride + offset)..], pose.Z);
                BinaryPrimitives.WriteInt32LittleEndian(bytes[(3 * stride + i * sizeof(int))..], pose.Dimension);
            }
            output.Write(bytes);
            return length;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static DirectorReplayActorPosition[] Read(Stream input, int count)
    {
        if (count < 0 || count > int.MaxValue / BytesPerPosition)
            throw new InvalidDataException("Invalid position page length.");
        int length = count * BytesPerPosition;
        int stride = count * sizeof(double);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Span<byte> bytes = buffer.AsSpan(0, length);
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new InvalidDataException("Unexpected trailing position data.");
            var positions = new DirectorReplayActorPosition[count];
            for (int i = 0; i < count; i++)
            {
                int offset = i * sizeof(double);
                positions[i] = new(
                    BinaryPrimitives.ReadDoubleLittleEndian(bytes[offset..]),
                    BinaryPrimitives.ReadDoubleLittleEndian(bytes[(stride + offset)..]),
                    BinaryPrimitives.ReadDoubleLittleEndian(bytes[(2 * stride + offset)..]),
                    BinaryPrimitives.ReadInt32LittleEndian(bytes[(3 * stride + i * sizeof(int))..]));
            }
            return positions;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}

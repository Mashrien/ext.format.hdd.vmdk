using System.Buffers.Binary;

namespace MnxDisk;

/// <summary>A bounded virtual cursor over a container stream owned by its caller.</summary>
internal abstract class DiskStream : Stream {
    protected readonly Stream Image;
    protected readonly Action Check;
    private long position;
    protected long Capacity;
    internal abstract bool SupportsEdits { get; }

    protected DiskStream(Stream image, Action check) {
        Image = image;
        Check = check;
        }
    public override bool CanRead => Image.CanRead;
    public override bool CanSeek => true;
    public override bool CanWrite => Image.CanWrite && SupportsEdits;
    public override long Length => Capacity;
    public override long Position {
        get => position;
        set {
            if (value < 0) {
                throw new ArgumentOutOfRangeException(nameof(value));
                }
            position = value;
            }
        }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer) {
        Check();
        if (position >= Capacity) {
            return 0;
            }
        int count = (int)Math.Min(buffer.Length, Capacity - position);
        ReadVirtual(position, buffer[..count]);
        position += count;
        return count;
        }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) {
        Check();
        if (!CanWrite) {
            throw new NotSupportedException("This VMDK layout is read-only.");
            }
        if (position > Capacity - buffer.Length) {
            throw new IOException("A disk write exceeds its virtual capacity.");
            }
        WriteVirtual(position, buffer);
        position += buffer.Length;
        }
    protected abstract void ReadVirtual(long offset, Span<byte> destination);
    protected abstract void WriteVirtual(long offset, ReadOnlySpan<byte> source);
    public override long Seek(long offset, SeekOrigin origin) {
        Position = origin switch {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
        return Position;
        }
    public override void SetLength(long value) => throw new NotSupportedException("Disk resizing is not a file operation.");
    public override void Flush() => Image.Flush();
    protected byte[] ReadPhysical(long offset, int length) {
        byte[] bytes = new byte[length];
        ReadPhysical(offset, bytes);
        return bytes;
        }
    protected void ReadPhysical(long offset, Span<byte> destination) {
        if (offset < 0 || offset > Image.Length - destination.Length) {
            throw new InvalidDataException("A VMDK allocation points outside its extent.");
            }
        Image.Position = offset;
        Image.ReadExactly(destination);
        }
    protected void WritePhysical(long offset, ReadOnlySpan<byte> source) {
        if (offset < 0) {
            throw new InvalidDataException("Negative VMDK physical offset.");
            }
        Image.Position = offset;
        Image.Write(source);
        }
    protected static long Align(long value, long alignment) => checked((value + alignment - 1) / alignment * alignment);
    protected static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
    protected static ulong U64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
    protected static void Put32(Span<byte> data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(offset, 4), value);
    protected static void Put64(Span<byte> data, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(offset, 8), value);
    protected static bool PowerOfTwo(ulong value) => value != 0 && (value & (value - 1)) == 0;
    }

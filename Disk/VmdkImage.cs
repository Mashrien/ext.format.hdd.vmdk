using System.Text;
using DiskPlugin;

namespace MnxDisk;

/// <summary>One virtual disk over a standalone sparse image or checked descriptor extents.</summary>
internal sealed class VmdkImage : DiskStream {
    private sealed record Extent(long Start, long End, DiskStream Disk);
    private readonly List<Extent> extents = new List<Extent>();
    private readonly List<FileStream> ownedFiles = new List<FileStream>();
    internal VmdkDescriptor? Descriptor { get; }
    internal IReadOnlyList<string> BackingFiles => ownedFiles.Select(file => file.Name).ToArray();
    internal override bool SupportsEdits => (Descriptor?.AllowsEdits ?? true) && extents.All(extent => extent.Disk.SupportsEdits);
    internal string ArchiveVersion => Descriptor is null ? "1.0" : "2.0";

    internal VmdkImage(Stream image, string path, bool writable, Action check,
        IReadOnlyDictionary<string, string>? redirected = null) : base(image, check) {
        try {
            byte[] signature = ReadPhysical(0, 4);
            if (signature.AsSpan().SequenceEqual("KDMV"u8)) {
                VmdkSparse sparse = new VmdkSparse(image, check);
                if (sparse.DescriptorText is null) {
                    throw new NotSupportedException("Open the VMDK descriptor for an extent without embedded disk metadata.");
                    }
                Capacity = sparse.Length;
                extents.Add(new Extent(0, Capacity, sparse));
                }
            else {
                if (image.Length > 1024 * 1024) {
                    throw new InvalidDataException("A text VMDK descriptor exceeds the 1 MiB limit.");
                    }
                Descriptor = VmdkDescriptor.Parse(new UTF8Encoding(false, true).GetString(ReadPhysical(0, (int)image.Length)));
                foreach (VmdkExtentSpec specification in Descriptor.Extents) {
                    check();
                    string actual = Path.Combine(Path.GetDirectoryName(path)!, specification.Filename);
                    if (redirected is not null && redirected.TryGetValue(actual, out string? replacement)) {
                        actual = replacement;
                        ArchivePaths.CheckFile(actual);
                        }
                    else {
                        actual = VmdkDescriptor.Resolve(path, specification.Filename);
                        }
                    foreach (FileStream previous in ownedFiles) {
                        if (ArchivePaths.DiskComparer.Equals(previous.Name, actual) || ArchivePaths.HasSameFileIdentity(previous.Name, actual)) {
                            throw new NotSupportedException("Repeated or aliased backing extents are unsupported.");
                            }
                        }
                    FileStream file = new FileStream(actual, FileMode.Open, writable ? FileAccess.ReadWrite : FileAccess.Read,
                        FileShare.Read | FileShare.Delete);
                    ownedFiles.Add(file);
                    DiskStream disk = specification.Kind == "SPARSE"
                        ? new VmdkSparse(file, check)
                        : new FlatExtent(file, checked(specification.OffsetSectors * 512), checked(specification.Sectors * 512), check);
                    if (disk.Length != specification.Sectors * 512) {
                        disk.Dispose();
                        throw new InvalidDataException("The descriptor and sparse extent capacities disagree.");
                        }
                    long end = checked(Capacity + disk.Length);
                    if (end > 1L << 41) {
                        disk.Dispose();
                        throw new InvalidDataException("The VMDK virtual capacity exceeds 2 TiB.");
                        }
                    extents.Add(new Extent(Capacity, end, disk));
                    Capacity = end;
                    }
                }
            if (writable && !SupportsEdits) {
                throw new NotSupportedException("This VMDK layout is read-only; compressed, CBT, dirty and read-only extents cannot be edited.");
                }
            }
        catch {
            Dispose();
            throw;
            }
        }

    private Extent Find(long offset) {
        return extents.First(extent => offset >= extent.Start && offset < extent.End);
        }

    protected override void ReadVirtual(long offset, Span<byte> destination) {
        while (!destination.IsEmpty) {
            Check();
            Extent extent = Find(offset);
            int count = (int)Math.Min(destination.Length, extent.End - offset);
            extent.Disk.Position = offset - extent.Start;
            extent.Disk.ReadExactly(destination[..count]);
            destination = destination[count..];
            offset += count;
            }
        }

    protected override void WriteVirtual(long offset, ReadOnlySpan<byte> source) {
        while (!source.IsEmpty) {
            Check();
            Extent extent = Find(offset);
            int count = (int)Math.Min(source.Length, extent.End - offset);
            extent.Disk.Position = offset - extent.Start;
            extent.Disk.Write(source[..count]);
            source = source[count..];
            offset += count;
            }
        }

    internal void UpdateCids() {
        foreach (Extent extent in extents) {
            if (extent.Disk is VmdkSparse sparse) {
                sparse.UpdateCid();
                }
            }
        }

    public override void Flush() {
        foreach (Extent extent in extents) {
            extent.Disk.Flush();
            }
        foreach (FileStream file in ownedFiles) {
            file.Flush(flushToDisk: true);
            }
        Image.Flush();
        }

    protected override void Dispose(bool disposing) {
        if (disposing) {
            foreach (Extent extent in extents) {
                extent.Disk.Dispose();
                }
            foreach (FileStream file in ownedFiles) {
                file.Dispose();
                }
            }
        base.Dispose(disposing);
        }
    }

internal sealed class FlatExtent : DiskStream {
    private readonly long offset;
    internal override bool SupportsEdits => true;
    internal FlatExtent(Stream image, long offset, long length, Action check) : base(image, check) {
        if (offset < 0 || length <= 0 || offset > image.Length - length) {
            throw new InvalidDataException("A flat VMDK extent exceeds its backing file.");
            }
        this.offset = offset;
        Capacity = length;
        }
    protected override void ReadVirtual(long position, Span<byte> destination) => ReadPhysical(offset + position, destination);
    protected override void WriteVirtual(long position, ReadOnlySpan<byte> source) => WritePhysical(offset + position, source);
    }

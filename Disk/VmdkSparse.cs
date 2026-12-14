using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace MnxDisk;

/// <summary>Modern VMware sparse extent mapping, including redundant tables and compressed read-only grains.</summary>
internal sealed class VmdkSparse : DiskStream {
    private readonly int grainBytes;
    private readonly int entriesPerTable;
    private readonly long directoryOffset;
    private readonly long backupDirectoryOffset;
    private readonly uint[] directories;
    private readonly uint[] backupDirectories;
    private readonly uint[][] tables;
    private readonly bool compressed;
    private readonly bool zeroMarkers;
    private readonly List<(long Start, long End)> metadata = new List<(long, long)>();
    private readonly bool editable;
    private byte[]? decodedGrain;
    private long decodedIndex = -1;
    internal string? DescriptorText { get; }
    private readonly long descriptorOffset;
    private readonly int descriptorBytes;
    internal override bool SupportsEdits => editable;

    internal VmdkSparse(Stream image, Action check) : base(image, check) {
        byte[] header = ReadPhysical(0, 512);
        Require(header.AsSpan(0, 4).SequenceEqual("KDMV"u8), "Unsupported VMDK sparse extent signature.");
        uint version = U32(header, 4);
        uint flags = U32(header, 8);
        bool footer = U64(header, 56) == ulong.MaxValue;
        if (footer) {
            Require(Image.Length >= 1536 && Image.Length % 512 == 0, "A streamOptimized VMDK lacks its footer.");
            byte[] markers = ReadPhysical(Image.Length - 1536, 1536);
            Require(U32(markers, 8) == 0 && U32(markers, 12) == 3
                && markers.AsSpan(512, 4).SequenceEqual("KDMV"u8)
                && U64(markers, 1024) == 0 && U32(markers, 1032) == 0 && U32(markers, 1036) == 0,
                "Invalid VMDK footer/end-of-stream markers.");
            byte[] finalHeader = markers.AsSpan(512, 512).ToArray();
            Require(U64(finalHeader, 12) == U64(header, 12) && U64(finalHeader, 20) == U64(header, 20),
                "The VMDK header and footer geometries disagree.");
            header = finalHeader;
            version = U32(header, 4);
            flags = U32(header, 8);
            AddMetadata(Image.Length - 1536, 1536);
            }
        Require(version is >= 1 and <= 3 && (flags & ~0x30007U) == 0, "Unsupported sparse VMDK version or feature flags.");
        ushort algorithm = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(77));
        compressed = (flags & 0x10000) != 0;
        Require((compressed && algorithm == 1 && (flags & 0x20000) != 0) || (!compressed && algorithm == 0 && (flags & 0x20000) == 0),
            "Unsupported VMDK grain compression or marker layout.");
        Require(!footer || compressed, "Footer-backed uncompressed sparse extents are unsupported.");
        if ((flags & 1) != 0) {
            Require(header.AsSpan(73, 4).SequenceEqual(new byte[] { 10, 32, 13, 10 }), "VMDK newline corruption markers disagree.");
            }
        zeroMarkers = (flags & 4) != 0;
        ulong sectors = U64(header, 12);
        ulong grainSectors = U64(header, 20);
        Require(sectors > 0 && sectors <= (1UL << 32) && PowerOfTwo(grainSectors) && grainSectors is >= 1 and <= 4096,
            "The VMDK capacity or grain size exceeds supported bounds.");
        Capacity = checked((long)sectors * 512);
        grainBytes = checked((int)grainSectors * 512);
        uint count = U32(header, 44);
        Require(PowerOfTwo(count) && count <= 512, "Invalid VMDK grain table geometry.");
        entriesPerTable = (int)count;
        long grains = (Capacity + grainBytes - 1) / grainBytes;
        int directoryCount = checked((int)((grains + entriesPerTable - 1) / entriesPerTable));
        Require((long)directoryCount * entriesPerTable * 4 <= 64 * 1024 * 1024, "VMDK grain metadata exceeds the 64 MiB limit.");
        descriptorOffset = checked((long)U64(header, 28) * 512);
        Require(U64(header, 36) <= 2048, "VMDK descriptor exceeds the 1 MiB limit.");
        descriptorBytes = checked((int)U64(header, 36) * 512);
        Require(U64(header, 64) >= 1 && U64(header, 64) <= (ulong)(Image.Length / 512), "The VMDK overhead range is truncated.");
        AddMetadata(0, 512);
        if (descriptorBytes > 0) {
            AddMetadata(descriptorOffset, descriptorBytes);
            byte[] text = ReadPhysical(descriptorOffset, descriptorBytes);
            int zero = text.AsSpan().IndexOf((byte)0);
            DescriptorText = new UTF8Encoding(false, true).GetString(text, 0, zero < 0 ? text.Length : zero);
            VmdkDescriptor parsed = VmdkDescriptor.Parse(DescriptorText);
            Require(parsed.Extents.Count == 1 && parsed.Extents[0].Kind == "SPARSE" && parsed.Extents[0].Sectors == (long)sectors,
                "Embedded VMDK descriptors must describe this single sparse extent.");
            }
        directoryOffset = checked((long)U64(header, 56) * 512);
        backupDirectoryOffset = (flags & 2) == 0 ? 0 : checked((long)U64(header, 48) * 512);
        Require((flags & 2) == 0 || backupDirectoryOffset > 0, "The redundant VMDK directory is missing.");
        int directoryBytes = checked((int)Align(directoryCount * 4L, 512));
        AddMetadata(directoryOffset, directoryBytes);
        if (backupDirectoryOffset != 0) {
            AddMetadata(backupDirectoryOffset, directoryBytes);
            }
        directories = ReadPointers(directoryOffset, directoryCount);
        backupDirectories = backupDirectoryOffset == 0 ? new uint[directoryCount] : ReadPointers(backupDirectoryOffset, directoryCount);
        tables = new uint[directoryCount][];
        int tableBytes = checked((int)Align(entriesPerTable * 4L, 512));
        for (int index = 0; index < directoryCount; index++) {
            Check();
            Require(backupDirectoryOffset == 0 || (directories[index] == 0) == (backupDirectories[index] == 0),
                "Primary and redundant VMDK directories disagree.");
            if (directories[index] == 0) {
                tables[index] = new uint[entriesPerTable];
                continue;
                }
            long table = directories[index] * 512L;
            AddMetadata(table, tableBytes);
            tables[index] = ReadPointers(table, entriesPerTable);
            if (backupDirectoryOffset != 0) {
                long redundant = backupDirectories[index] * 512L;
                AddMetadata(redundant, tableBytes);
                Require(tables[index].AsSpan().SequenceEqual(ReadPointers(redundant, entriesPerTable)),
                    "Primary and redundant VMDK grain tables disagree.");
                }
            }
        ValidateAllocations(grains);
        editable = !compressed && version < 3 && header[72] == 0;
        }

    private uint[] ReadPointers(long offset, int count) {
        byte[] bytes = ReadPhysical(offset, checked(count * 4));
        uint[] values = new uint[count];
        for (int index = 0; index < count; index++) {
            values[index] = U32(bytes, index * 4);
            }
        return values;
        }

    private void AddMetadata(long offset, long length) {
        Require(offset >= 0 && length > 0 && offset <= Image.Length - length, "VMDK metadata lies outside its extent.");
        metadata.Add((offset, offset + length));
        }

    private void ValidateAllocations(long grains) {
        metadata.Sort((left, right) => left.Start.CompareTo(right.Start));
        for (int index = 1; index < metadata.Count; index++) {
            Require(metadata[index].Start >= metadata[index - 1].End, "VMDK metadata ranges overlap.");
            }
        List<(long Start, long End)> allocated = new List<(long, long)>();
        for (long index = 0; index < grains; index++) {
            Check();
            uint sector = tables[(int)(index / entriesPerTable)][(int)(index % entriesPerTable)];
            if (sector == 0 || (sector == 1 && zeroMarkers)) {
                continue;
                }
            long start = sector * 512L;
            long length = grainBytes;
            if (compressed) {
                byte[] marker = ReadPhysical(start, 12);
                uint size = U32(marker, 8);
                Require(U64(marker, 0) == (ulong)(index * (grainBytes / 512)) && size > 0 && size <= grainBytes * 2,
                    "Invalid compressed VMDK grain marker.");
                length = checked(12L + size);
                }
            Require(start >= 512 && start <= Image.Length - length, "A VMDK grain lies outside its extent.");
            int first = 0;
            int last = metadata.Count;
            while (first < last) {
                int middle = first + (last - first) / 2;
                if (metadata[middle].End <= start) {
                    first = middle + 1;
                    }
                else {
                    last = middle;
                    }
                }
            Require(first == metadata.Count || start + length <= metadata[first].Start, "A VMDK grain overlaps container metadata.");
            Require(allocated.Count < 4 * 1024 * 1024, "The allocated VMDK grain catalogue exceeds its bounded limit.");
            allocated.Add((start, start + length));
            }
        allocated.Sort((left, right) => left.Start.CompareTo(right.Start));
        for (int index = 1; index < allocated.Count; index++) {
            Require(allocated[index].Start >= allocated[index - 1].End, "VMDK grain allocations overlap.");
            }
        }

    protected override void ReadVirtual(long offset, Span<byte> destination) {
        while (!destination.IsEmpty) {
            Check();
            long grain = offset / grainBytes;
            int within = (int)(offset % grainBytes);
            int count = Math.Min(destination.Length, grainBytes - within);
            uint sector = tables[(int)(grain / entriesPerTable)][(int)(grain % entriesPerTable)];
            if (sector == 0 || (sector == 1 && zeroMarkers)) {
                destination[..count].Clear();
                }
            else if (compressed) {
                if (decodedIndex != grain) {
                    byte[] marker = ReadPhysical(sector * 512L, 12);
                    byte[] encoded = ReadPhysical(sector * 512L + 12, checked((int)U32(marker, 8)));
                    using MemoryStream bytes = new MemoryStream(encoded, writable: false);
                    using ZLibStream decoder = new ZLibStream(bytes, CompressionMode.Decompress);
                    decodedGrain ??= new byte[grainBytes];
                    int expected = (int)Math.Min(grainBytes, Capacity - grain * grainBytes);
                    int total = 0;
                    while (total < grainBytes) {
                        Check();
                        int read = decoder.Read(decodedGrain.AsSpan(total, Math.Min(65536, grainBytes - total)));
                        if (read == 0) {
                            break;
                            }
                        total += read;
                        }
                    Require(total >= expected && decoder.ReadByte() == -1, "A compressed VMDK grain has an invalid expanded size.");
                    uint first = 1;
                    uint second = 0;
                    for (int index = 0; index < total; index++) {
                        first = (first + decodedGrain[index]) % 65521;
                        second = (second + first) % 65521;
                        }
                    Require(encoded.Length >= 6 && BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(encoded.Length - 4)) == ((second << 16) | first),
                        "A compressed VMDK grain has an invalid or truncated zlib checksum.");
                    decodedIndex = grain;
                    }
                decodedGrain!.AsSpan(within, count).CopyTo(destination);
                }
            else {
                ReadPhysical(sector * 512L + within, destination[..count]);
                }
            offset += count;
            destination = destination[count..];
            }
        }

    protected override void WriteVirtual(long offset, ReadOnlySpan<byte> source) {
        while (!source.IsEmpty) {
            Check();
            long grain = offset / grainBytes;
            int directory = (int)(grain / entriesPerTable);
            int entry = (int)(grain % entriesPerTable);
            int within = (int)(offset % grainBytes);
            int count = Math.Min(source.Length, grainBytes - within);
            uint sector = tables[directory][entry];
            if (sector == 0 || (sector == 1 && zeroMarkers)) {
                if (!source[..count].ContainsAnyExcept((byte)0)) {
                    offset += count;
                    source = source[count..];
                    continue;
                    }
                EnsureTable(directory);
                long start = Align(Image.Length, grainBytes);
                Require(start / 512 <= uint.MaxValue && start <= uint.MaxValue * 512L - grainBytes,
                    "The sparse extent exceeds its 32-bit sector allocation limit.");
                Image.SetLength(start + grainBytes);
                sector = checked((uint)(start / 512));
                tables[directory][entry] = sector;
                WritePointer(directories[directory] * 512L + entry * 4L, sector);
                if (backupDirectoryOffset != 0) {
                    WritePointer(backupDirectories[directory] * 512L + entry * 4L, sector);
                    }
                }
            WritePhysical(sector * 512L + within, source[..count]);
            offset += count;
            source = source[count..];
            }
        }

    private void EnsureTable(int directory) {
        if (directories[directory] != 0) {
            return;
            }
        long size = Align(entriesPerTable * 4L, 512);
        long start = Align(Image.Length, 512);
        Image.SetLength(checked(start + size * (backupDirectoryOffset == 0 ? 1 : 2)));
        directories[directory] = checked((uint)(start / 512));
        WritePointer(directoryOffset + directory * 4L, directories[directory]);
        if (backupDirectoryOffset != 0) {
            backupDirectories[directory] = checked((uint)((start + size) / 512));
            WritePointer(backupDirectoryOffset + directory * 4L, backupDirectories[directory]);
            }
        }

    private void WritePointer(long offset, uint value) {
        Span<byte> bytes = stackalloc byte[4];
        Put32(bytes, 0, value);
        WritePhysical(offset, bytes);
        }

    internal void UpdateCid() {
        if (DescriptorText is null) {
            return;
            }
        string text = VmdkDescriptor.Parse(DescriptorText).WithChanges(null);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        Require(bytes.Length < descriptorBytes, "The updated embedded descriptor exceeds its reserved space.");
        byte[] padded = new byte[descriptorBytes];
        bytes.CopyTo(padded, 0);
        WritePhysical(descriptorOffset, padded);
        }

    internal static void Create(Stream image, long capacity, string filename, Action check) {
        const int grainSectors = 128;
        const int entries = 512;
        long sectors = checked((capacity + 511) / 512);
        int tables = checked((int)((sectors + grainSectors * entries - 1) / (grainSectors * entries)));
        int directorySectors = checked((int)Align(tables * 4L, 512) / 512);
        long redundantDirectory = 21;
        long redundantTables = redundantDirectory + directorySectors;
        long directory = redundantTables + tables * 4L;
        long primaryTables = directory + directorySectors;
        long data = Align(primaryTables + tables * 4L, grainSectors);
        image.SetLength(checked(data * 512));
        byte[] header = new byte[512];
        "KDMV"u8.CopyTo(header);
        Put32(header, 4, 1);
        Put32(header, 8, 3);
        Put64(header, 12, (ulong)sectors);
        Put64(header, 20, grainSectors);
        Put64(header, 28, 1);
        Put64(header, 36, 20);
        Put32(header, 44, entries);
        Put64(header, 48, (ulong)redundantDirectory);
        Put64(header, 56, (ulong)directory);
        Put64(header, 64, (ulong)data);
        new byte[] { 10, 32, 13, 10 }.CopyTo(header, 73);
        image.Position = 0;
        image.Write(header);
        string descriptor = "# Disk DescriptorFile\nversion=1\nCID=" + Random.Shared.NextInt64(0, 1L << 32).ToString("x8")
            + "\nparentCID=ffffffff\ncreateType=\"monolithicSparse\"\n\nRW " + sectors.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " SPARSE \"" + filename + "\"\n\nddb.adapterType = \"lsilogic\"\n";
        byte[] text = Encoding.UTF8.GetBytes(descriptor);
        Require(text.Length < 20 * 512, "The VMDK descriptor is too long.");
        image.Position = 512;
        image.Write(text);
        byte[] pointers = new byte[directorySectors * 512];
        for (int index = 0; index < tables; index++) {
            check();
            Put32(pointers, index * 4, checked((uint)(redundantTables + index * 4L)));
            }
        image.Position = redundantDirectory * 512;
        image.Write(pointers);
        for (int index = 0; index < tables; index++) {
            Put32(pointers, index * 4, checked((uint)(primaryTables + index * 4L)));
            }
        image.Position = directory * 512;
        image.Write(pointers);
        image.Flush();
        }

    private static void Require(bool condition, string message) {
        if (!condition) {
            throw new InvalidDataException(message);
            }
        }
    }

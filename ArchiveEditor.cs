using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MnxDisk;
using MnxDisk.Fat;

namespace DiskPlugin;

/// <summary>Edits FAT only inside private copies; descriptor publication is the multi-file commit point.</summary>
internal static class ArchiveEditor {
    private sealed record Snapshot(string Path, long Length, DateTime Modified);
    private sealed record ExtentCopy(string Original, string Destination, PendingFile Stage);

    internal static PluginResponse Apply(PluginRequest request, string target, Action check) {
        string identity = OperatingSystem.IsWindows() ? target.ToUpperInvariant() : target;
        string name = "mnx-vmdk-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        using Mutex writer = new Mutex(false, name);
        try {
            while (!writer.WaitOne(100)) {
                check();
                }
            }
        catch (AbandonedMutexException) {
            // Atomic publication leaves the previous descriptor/image intact.
            }
        try {
            check();
            return Edit(request, target, check);
            }
        finally {
            writer.ReleaseMutex();
            }
        }

    private static PluginResponse Edit(PluginRequest request, string target, Action check) {
        bool creating = request.Operation == "create";
        bool existed = ArchivePaths.Inspect(target).HasValue;
        if (creating) {
            ArchivePaths.CheckOutput(target, request.Overwrite);
            }
        else {
            ArchivePaths.CheckFile(target);
            }
        List<Snapshot> snapshots = new List<Snapshot>();
        if (existed) {
            snapshots.Add(Capture(target));
            }
        using ArchiveSession? original = creating ? null : new ArchiveSession(target, check);
        if (original is not null && !original.CanRewrite) {
            throw new NotSupportedException("The VMDK contains compressed, CBT, dirty or read-only extents and cannot be edited safely.");
            }
        using PendingFile stage = new PendingFile(target);
        List<ExtentCopy> copies = new List<ExtentCopy>();
        List<string> published = new List<string>();
        bool committed = false;
        try {
            Dictionary<string, string> redirected = new Dictionary<string, string>(ArchivePaths.DiskComparer);
            Dictionary<string, string> newNames = new Dictionary<string, string>(StringComparer.Ordinal);
            if (creating) {
                DiskFormat.Create(stage.Output, target, EstimateCapacity(request, target, check), check);
                }
            else {
                original!.File.Position = 0;
                Streams.CopyExactly(original.File, stage.Output, original.File.Length, check);
                if (original.Disk.Descriptor is not null) {
                    string transaction = Guid.NewGuid().ToString("N");
                    foreach (VmdkExtentSpec extent in original.Disk.Descriptor.Extents) {
                        check();
                        string source = VmdkDescriptor.Resolve(target, extent.Filename);
                        snapshots.Add(Capture(source));
                        string filename = "mnx-" + transaction + "-extent-" + copies.Count.ToString("000") + ".vmdk";
                        string destination = Path.Combine(Path.GetDirectoryName(target)!, filename);
                        PendingFile pending = new PendingFile(destination);
                        copies.Add(new ExtentCopy(source, destination, pending));
                        using FileStream input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                        Streams.CopyExactly(input, pending.Output, input.Length, check);
                        pending.Finish();
                        redirected.Add(source, pending.Name);
                        newNames.Add(extent.Filename, filename);
                        }
                    }
                }
            using (VmdkImage disk = new VmdkImage(stage.Output, target, true, check, redirected)) {
                IReadOnlyList<FatPartition> volumes = FatDisk.OpenVolumes(disk, check);
                ApplyToVolumes(volumes, request, target, original?.BackingFiles ?? [], check);
                foreach (FatPartition volume in volumes) {
                    volume.Volume.Flush();
                    }
                disk.UpdateCids();
                disk.Flush();
                }
            if (original?.Disk.Descriptor is not null) {
                // Clone names become visible together when this descriptor is renamed.
                // Retain old extents: other descriptors/snapshots may still refer to them.
                byte[] descriptor = Encoding.UTF8.GetBytes(original.Disk.Descriptor.WithChanges(newNames));
                stage.Output.Position = 0;
                stage.Output.SetLength(descriptor.Length);
                stage.Output.Write(descriptor);
                }
            if (!OperatingSystem.IsWindows()) {
                foreach (ExtentCopy copy in copies) {
                    // Keep private clones writable until editing finishes, even when
                    // the original backing file has read-only permission bits.
                    File.SetUnixFileMode(copy.Stage.Name, File.GetUnixFileMode(copy.Original));
                    }
                if (existed) {
                    File.SetUnixFileMode(stage.Output.SafeFileHandle, File.GetUnixFileMode(target));
                    }
                }
            stage.Finish();
            Dictionary<string, string> validationFiles = copies.ToDictionary(copy => copy.Destination, copy => copy.Stage.Name, ArchivePaths.DiskComparer);
            PluginResponse response;
            using (ArchiveSession validation = new ArchiveSession(stage.Name, check, validationFiles)) {
                response = validation.Listing();
                }
            if (JsonSerializer.SerializeToUtf8Bytes(response, PluginJson.Default.PluginResponse).Length > PluginProtocol.MaxMessageBytes) {
                throw new InvalidDataException("The updated disk catalogue exceeds the host message limit.");
                }
            foreach (Snapshot snapshot in snapshots) {
                check();
                ArchivePaths.CheckFile(snapshot.Path);
                FileInfo current = new FileInfo(snapshot.Path);
                if (current.Length != snapshot.Length || current.LastWriteTimeUtc != snapshot.Modified) {
                    throw new IOException("A VMDK container or backing extent changed during the edit.");
                    }
                }
            original?.Dispose();
            check();
            foreach (ExtentCopy copy in copies) {
                copy.Stage.Commit(overwrite: false);
                published.Add(copy.Destination);
                check();
                }
            stage.Commit(existed);
            committed = true;
            return response;
            }
        finally {
            foreach (ExtentCopy copy in copies) {
                copy.Stage.Dispose();
                }
            if (!committed) {
                foreach (string path in published) {
                    File.Delete(path);
                    }
                }
            }
        }

    private static Snapshot Capture(string path) {
        ArchivePaths.CheckFile(path);
        FileInfo file = new FileInfo(path);
        return new Snapshot(path, file.Length, file.LastWriteTimeUtc);
        }

    private static long EstimateCapacity(PluginRequest request, string target, Action check) {
        long allocated = 0;
        int count = 0;
        Stack<string> pending = new Stack<string>((request.Sources ?? []).Select(ArchivePaths.AbsoluteFile));
        while (pending.TryPop(out string? path)) {
            check();
            if (++count > PluginProtocol.MaxEntries) {
                throw new InvalidDataException("Too many source entries for one VMDK.");
                }
            RejectContainerSource(path, target, []);
            FileAttributes attributes = ArchivePaths.Inspect(path) ?? throw new FileNotFoundException("A source is missing.", path);
            if ((attributes & FileAttributes.Directory) != 0) {
                allocated = checked(allocated + 65536);
                foreach (string child in Directory.EnumerateFileSystemEntries(path)) {
                    if (pending.Count >= PluginProtocol.MaxEntries) {
                        throw new InvalidDataException("Too many pending source paths.");
                        }
                    pending.Push(child);
                    }
                }
            else {
                ArchivePaths.CheckFile(path);
                long length = new FileInfo(path).Length;
                if (length > uint.MaxValue) {
                    throw new NotSupportedException("FAT files are limited to 4 GiB minus one byte.");
                    }
                allocated = checked(allocated + (length + 65535) / 65536 * 65536);
                }
            }
        long capacity = checked(allocated + allocated / 4 + 64L * 1024 * 1024);
        capacity = checked((capacity + 1048575) / 1048576 * 1048576);
        if (capacity > 256L * 1024 * 1024 * 1024) {
            throw new NotSupportedException("The requested filesystem exceeds the bounded FAT formatter capacity.");
            }
        return capacity;
        }

    private static void ApplyToVolumes(IReadOnlyList<FatPartition> volumes, PluginRequest request, string target,
        IReadOnlyList<string> backing, Action check) {
        if (request.Operation is "create" or "add") {
            if (request.Operation == "add" && (request.Sources is null || request.Sources.Length == 0)) {
                throw new InvalidDataException("Adding requires at least one source.");
                }
            string folder = string.IsNullOrEmpty(request.Folder) ? "" : ArchivePaths.Entry(request.Folder) + "/";
            Stack<(string Source, string Name)> pending = new Stack<(string, string)>();
            foreach (string source in request.Sources ?? []) {
                string path = ArchivePaths.AbsoluteFile(source);
                pending.Push((path, folder + Path.GetFileName(path)));
                }
            int count = 0;
            while (pending.TryPop(out (string Source, string Name) item)) {
                check();
                if (++count > PluginProtocol.MaxEntries) {
                    throw new InvalidDataException("Too many source entries for one edit.");
                    }
                RejectContainerSource(item.Source, target, backing);
                FileAttributes attributes = ArchivePaths.Inspect(item.Source) ?? throw new FileNotFoundException("A source is missing.", item.Source);
                (FatVolume volume, string name) = Resolve(volumes, ArchivePaths.Entry(item.Name));
                if ((attributes & FileAttributes.Directory) != 0) {
                    volume.AddDirectory(name);
                    foreach (string child in Directory.EnumerateFileSystemEntries(item.Source)) {
                        if (pending.Count >= PluginProtocol.MaxEntries) {
                            throw new InvalidDataException("Too many pending source paths.");
                            }
                        pending.Push((child, item.Name + "/" + Path.GetFileName(child)));
                        }
                    }
                else {
                    AddFile(volume, name, item.Source, target, backing, overwrite: false);
                    }
                }
            }
        else if (request.Operation == "replace") {
            if (request.Sources?.Length != 1) {
                throw new InvalidDataException("Replace requires exactly one source file.");
                }
            (FatVolume volume, string name) = Resolve(volumes, ArchivePaths.Entry(request.EntryPath));
            if (!volume.Entries.Any(entry => !entry.IsDirectory && entry.Path.Equals(name, StringComparison.OrdinalIgnoreCase))) {
                throw new FileNotFoundException("Replace requires an existing FAT file.");
                }
            AddFile(volume, name, ArchivePaths.AbsoluteFile(request.Sources[0]), target, backing, overwrite: true);
            }
        else if (request.Operation == "delete") {
            string[] selected = request.EntryPaths ?? [];
            if (selected.Length == 0 || selected.Length > PluginProtocol.MaxEntries) {
                throw new InvalidDataException("Select one or more FAT entries to delete.");
                }
            List<string> removed = new List<string>();
            foreach (string path in selected.Select(ArchivePaths.Entry).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name.Length)) {
                check();
                if (removed.Any(parent => path.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase))) {
                    continue;
                    }
                (FatVolume volume, string name) = Resolve(volumes, path);
                volume.Remove(name);
                removed.Add(path);
                }
            }
        }

    private static void AddFile(FatVolume volume, string name, string source, string target, IReadOnlyList<string> backing, bool overwrite) {
        RejectContainerSource(source, target, backing);
        ArchivePaths.CheckFile(source);
        using FileStream input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = input.Length;
        DateTime modified = File.GetLastWriteTimeUtc(input.SafeFileHandle);
        volume.AddFile(name, input, length, overwrite);
        if (input.Length != length || File.GetLastWriteTimeUtc(input.SafeFileHandle) != modified) {
            throw new IOException("The input file changed during the disk edit.");
            }
        }

    private static void RejectContainerSource(string source, string target, IReadOnlyList<string> backing) {
        foreach (string path in backing.Prepend(target)) {
            if (ArchivePaths.DiskComparer.Equals(source, path)
                || (File.Exists(source) && File.Exists(path) && ArchivePaths.HasSameFileIdentity(source, path))) {
                throw new IOException("A VMDK or its backing extent cannot be included in its own filesystem.");
                }
            }
        }

    private static (FatVolume Volume, string Name) Resolve(IReadOnlyList<FatPartition> volumes, string path) {
        foreach (FatPartition partition in volumes) {
            if (partition.Name.Length == 0) {
                return (partition.Volume, path);
                }
            if (path.StartsWith(partition.Name + "/", StringComparison.OrdinalIgnoreCase)) {
                return (partition.Volume, path[(partition.Name.Length + 1)..]);
                }
            }
        if (volumes.Count == 1 && !path.Equals(volumes[0].Name, StringComparison.OrdinalIgnoreCase)) {
            return (volumes[0].Volume, path);
            }
        throw new IOException("Choose a FAT partition directory; partition roots cannot be replaced or deleted.");
        }
    }

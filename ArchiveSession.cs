using MnxDisk;
using MnxDisk.Fat;

namespace DiskPlugin;

internal sealed class ArchiveSession : IDisposable {
    internal FileStream File { get; }
    internal VmdkImage Disk { get; }
    internal IReadOnlyList<FatPartition> Volumes { get; }
    internal Dictionary<string, Member> Index { get; } = new Dictionary<string, Member>(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlyList<string> BackingFiles => Disk.BackingFiles;
    internal bool CanRewrite => Disk.SupportsEdits;

    internal ArchiveSession(string path, Action check, IReadOnlyDictionary<string, string>? redirected = null) {
        ArchivePaths.CheckFile(path);
        File = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        VmdkImage? disk = null;
        try {
            disk = new VmdkImage(File, path, false, check, redirected);
            Disk = disk;
            Volumes = FatDisk.OpenVolumes(Disk, check);
            foreach (FatPartition partition in Volumes) {
                if (partition.Name.Length > 0) {
                    Index.Add(partition.Name, new Member(partition.Name, 0, () => Stream.Null, true));
                    }
                foreach (FatEntry entry in partition.Volume.Entries) {
                    check();
                    string name = partition.Name.Length == 0 ? entry.Path : partition.Name + "/" + entry.Path;
                    ArchivePaths.Entry(name);
                    Member member = new Member(name, entry.Length, () => partition.Volume.OpenRead(entry.Path), entry.IsDirectory);
                    if (Index.Count >= PluginProtocol.MaxEntries || !Index.TryAdd(name, member)) {
                        throw new InvalidDataException("The FAT catalogue contains duplicate paths or exceeds the host limit.");
                        }
                    }
                }
            }
        catch {
            disk?.Dispose();
            File.Dispose();
            throw;
            }
        }

    internal Member Find(string? path) {
        string name = ArchivePaths.Entry(path);
        return Index.TryGetValue(name, out Member? member) ? member : throw new FileNotFoundException("Disk file does not exist: " + name);
        }

    internal PluginResponse Listing() {
        return new PluginResponse {
            ArchiveVersion = Disk.ArchiveVersion,
            AvailableActions = CanRewrite ? NativeExports.AllActions : NativeExports.ReadActions,
            Entries = Index.Values.Select(member => new PluginEntry(member.Path, member.Length, member.IsDirectory)).ToArray(),
            };
        }

    public void Dispose() {
        Disk.Dispose();
        File.Dispose();
        }
    }

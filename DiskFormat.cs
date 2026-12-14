using MnxDisk;
using MnxDisk.Fat;

namespace DiskPlugin;

internal static class DiskFormat {
    internal static readonly PluginFormat Description = new PluginFormat(
        "hdd.vmdk", "VMDK FAT filesystem", typeof(DiskFormat).Assembly.GetName().Version!.ToString(), "3.1.0", "3.1.999.65535",
        [".vmdk"], [
            new PluginFormatVersion("1.0", "4B444D56", NativeExports.AllActions),
            new PluginFormatVersion("2.0", "23204469736B2044657363726970746F7246696C65", NativeExports.AllActions),
            new PluginFormatVersion("2.1", "76657273696F6E3D", NativeExports.AllActions),
            ], "1.0");

    internal static void Create(Stream container, string path, long capacity, Action check) {
        string name = Path.GetFileName(path);
        if (name.Any(character => char.IsControl(character) || character is '"' or '\\')) {
            throw new InvalidDataException("The VMDK filename cannot be represented in its descriptor.");
            }
        VmdkSparse.Create(container, capacity, name, check);
        using VmdkImage disk = new VmdkImage(container, path, true, check);
        FatVolume.Format(disk, 0, disk.Length, check, "MNX VMDK", 32);
        }
    }

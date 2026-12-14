# MNX VMDK filesystem plugin

Native MNXP ABI 1 provider for **MNX hosts 3.1.0–3.1.999.65535**. The release line is
**1.1.0**, with an automatically reserved fourth build component (`1.1.0.N`). This
provider browses files inside FAT filesystems in VMware virtual disks; it does not expose
the virtual sectors as a pretend archive member and never mounts the disk.

## Supported layouts and operations

| VMDK layout | FAT browse / extract / preview | Add / replace / delete |
| --- | --- | --- |
| Standalone monolithic sparse, versions 1–2 | Yes | Yes |
| Text descriptor with sibling FLAT/SPARSE extents | Yes | Yes, when every extent is writable and supported |
| streamOptimized zlib-compressed grains | Yes | Read-only |
| Version-3 CBT, dirty or RDONLY extents | Yes, if the filesystem validates | Read-only |

Create makes a monolithic sparse disk containing a FAT32 superfloppy. Capacity is
estimated from the selected files, directory overhead, 25% headroom, and 64 MiB reserve;
it is rounded to MiB. There is no disk resize operation. Existing FAT12, FAT16 and FAT32
volumes are supported, including superfloppies and FAT partitions found through validated
MBR/extended partition or GPT tables. Partitioned disks appear under `partitionN/`.
Other partitions, boot sectors, unused regions and container metadata remain in the
physical clone. Disks without a supported FAT filesystem fail explicitly.

Sparse mapping checks header geometry, grain directories/tables, redundant-table
agreement, physical ranges and overlapping allocations. Unallocated and explicit-zero
grains read as zeros. Writes allocate grains only in the private clone and update both
primary and redundant maps. Compressed reads retain at most one decoded grain and check
its zlib Adler32 independently. Parent/snapshot chains are rejected rather than treating
missing parent data as zeros.

The descriptor matcher recognizes standard `# Disk DescriptorFile` and `version=`
headers. Binary sparse disks use the `KDMV` signature. Nonstandard leading comments,
whitespace or a BOM can prevent discovery by the host's fixed magic matcher, even if a
direct request could parse the text.

## Safe staged edits

A standalone edit copies the physical container to an exclusively created sibling stage,
changes only FAT regions through the VMDK mapper, flushes, validates the resulting
filesystem, then atomically replaces the original pathname. Source size/time snapshots
and all original container/backing-file size/time snapshots are checked before commit.
Cancellation before commit leaves the original bytes intact. CIDs are refreshed.

Descriptor disks require several files. Their backing extents are cloned to private
stages, edited and flushed, then published under new unique sibling filenames. The
updated descriptor is the final atomic commit point. Existing descriptor text metadata
and virtual extent layout are retained; only extent filenames and CID change. Failed or
cancelled publication cleans new files. The **old backing extents are deliberately
retained** because another descriptor or snapshot may reference them. Successive edits
therefore consume extra disk space; old extent cleanup is an explicit user decision.
A process or machine crash before descriptor publication can leave unreferenced new
extent files, but does not redirect the old descriptor to partial data.

No read, listing or preview operation extracts payloads to temporary files. Native
positional preview reads access the virtual disk directly; streamOptimized input uses
bounded in-memory grain decompression. Extraction writes ordinary files through sibling
stages. Cancellation during a file's write preserves its prior destination, while earlier
files in a multi-file extraction may already have committed. Created directories can
remain after a cancelled extraction.

Archive entry paths and every existing filesystem ancestor are checked against traversal,
symlinks/reparse points, devices and reserved names. Sources cannot be the container, a
backing extent or their hard links; extraction cannot overwrite these files or aliases.
Descriptor extent paths must be plain sibling filenames, with no traversal or directory
components. Checks assume another process is not maliciously replacing path components
concurrently. The plugin never modifies the original disk in place.

## Limits

- Supported filesystems are FAT12/16/32. NTFS, exFAT, ext-family and other filesystems are
  not exposed as editable raw data. Sparse/descriptor disk support does not imply support
  for every guest filesystem.
- Legacy COWD/VMFS sparse, SEsparse, parent/snapshot chains, encrypted disks, ZERO/NOACCESS
  extents, repeated/aliased backing files and unknown feature flags are rejected.
  Standalone sparse extents without an embedded descriptor must be opened through their
  disk descriptor. CBT descriptors and dirty sparse headers are read-only.
- Virtual capacity is at most 2 TiB; create is bounded to 256 GiB by the FAT formatter.
  FAT files are limited to 4 GiB minus one byte. No partitioning or image resize is offered.
- Sparse grain sizes: powers of two from 512 bytes to 2 MiB; at most 512 pointers per
  grain table, 64 MiB of grain table data, and 4 million allocated grain records.
  Descriptor text is limited to 1 MiB and 128 extents. Compressed grains must use zlib
  with markers and a valid footer when the grain directory is stored at EOF.
- FAT bounds include 4 million clusters, 32 MiB per FAT, 16 MiB per directory and 250,000
  entries. Existing FAT copies must agree. Existing unsupported/corrupt metadata is
  rejected rather than silently rewritten.
- Host limits: 250,000 entries, 4,096 path characters, 128 levels, 255 characters per
  component, 64 MiB JSON messages and 512 MiB buffered previews. Streaming previews are
  not constrained to 512 MiB. FAT names are case-insensitive and source timestamps are
  represented through FAT's own timestamp conventions.

## Build and verification

```sh
./build.sh
python3 tests/smoke.py
```

Output: `../MNX_Builds/ext.format.hdd.vmdk/linux-x64/ext.format.hdd.vmdk.mnxp`.
Compiler intermediates stay under that plugin's `.build/` subtree. The .NET 10 SDK and
NativeAOT C toolchain are required; the compiler pack minimum is 10.0.14. x64 uses the
existing explicit `x86-64-v3` baseline. `BuildNumber.txt` is atomically incremented for
actual builds through `PluginBuild.targets`; all assembly/descriptor versions agree.

`build.ps1` provides the Windows NativeAOT build. Windows compilation and runtime behavior
have not been tested here. There are no external runtime packages or codec processes;
compressed grains use BCL `ZLibStream`, and the FAT/container logic is internal C#.

The single consolidated smoke uses isolated temporary images and the actual native ABI.
It covers monolithic sparse CRUD, empty directories, Unicode/spaces, buffer/positional
previews, stale sizes, cancellation preservation, descriptor-backed editing and compressed
read-only input. `qemu-img`, `mcopy` and `fsck.fat` serve only as independent test oracles;
no disk is mounted and no desktop GUI is launched. The SPARSE descriptor extent path is
implemented but is not an additional independent oracle variant in that check.

The shared FAT source is vendored from the MNX floppy plugin. `LICENSE` applies to this
project. VMDK field definitions were checked against the primary
[QEMU VMDK implementation](https://github.com/qemu/qemu/blob/master/block/vmdk.c); no QEMU
implementation was linked or copied as a runtime dependency.

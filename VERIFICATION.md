# VMDK verification

Linux x64 NativeAOT release **1.1.0.5**, native ABI 1, host range
**3.1.0–3.1.999.65535**. Built with `./build.sh`; no compiler warnings or errors
were reported in the final build. All seven MNXP exports are present.

Artifact: `../MNX_Builds/ext.format.hdd.vmdk/linux-x64/ext.format.hdd.vmdk.mnxp`

- Size: 4,275,080 bytes
- SHA-256: `5ba0440c6c1f722602cf4f143fce8b5b3cf6bda4c0d0bdc5209a3f85e8695ffc`
- Build log: `../MNX_Builds/ext.format.hdd.vmdk/build-final.log`
- Smoke log: `../MNX_Builds/ext.format.hdd.vmdk/smoke-final.log`

The final consolidated `python3 tests/smoke.py` completed successfully: **25 native
groups**, plus independent `qemu-img`, `mcopy` and `fsck.fat -n` checks. Fixtures
were isolated temporary files; no image was mounted and no desktop was opened.

The check covers creation and enumeration, Unicode/spaces, empty directories,
buffered and positional previews, forward/backward reads, cancelled preview reads,
stale entry-size rejection, extraction, replacement, addition and recursive deletion.
It verifies a monolithic sparse disk through QEMU conversion and mtools content
comparison, then verifies a QEMU-created flat descriptor disk through an edit and
second conversion. That edit preserves custom descriptor metadata and the original
backing extent, publishes a new extent, and refuses extraction over its active
backing file. A QEMU streamOptimized fixture is readable and explicitly read-only.
Mid-write cancellation preserves original bytes and removes stages. Corrupt
redundant mapping data and descriptor path traversal are rejected. Removing the
last source tree leaves a valid empty FAT filesystem.

Two issues exposed during this focused check were corrected before the final pass:
the shared FAT formatter now writes the root volume-label entry matching the BPB,
and externally padded VMDK descriptors accept terminal NUL padding while rejecting
embedded NULs. The final run includes the independent FAT check and padded-descriptor
preview. Earlier harness and implementation failures were followed by focused
retries of this same consolidated check, not a format-variant test matrix.

Windows build instructions are provided but Windows compilation and execution are
untested. Descriptor SPARSE extents are implemented but were not tested as another
independent oracle variant. Shared FAT partition and FAT12/16 code is vendored from
the floppy plugin; this VMDK check uses FAT32 superfloppies. Read the README for
unsupported layouts, resource bounds and retained-old-extent behavior.

#!/usr/bin/env python3
"""Focused native-ABI smoke test. Uses isolated temporary files; no desktop or installed host changes."""
import ctypes
import gzip
import hashlib
import io
import json
from pathlib import Path
import subprocess
import sys
import re
import struct
import tempfile

PLUGIN = Path(sys.argv[1] if len(sys.argv) > 1 else Path(__file__).resolve().parents[2] / 'MNX_Builds/ext.format.hdd.vmdk/linux-x64/ext.format.hdd.vmdk.mnxp')
lib = ctypes.CDLL(str(PLUGIN))
P = ctypes.c_void_p
I = ctypes.c_int
L = ctypes.c_int64
CANCEL = ctypes.CFUNCTYPE(I, P)
lib.mnx_plugin_abi_version.restype = ctypes.c_uint
lib.mnx_plugin_request.argtypes = [P, I, P, P, ctypes.POINTER(P), ctypes.POINTER(I)]
lib.mnx_plugin_read_entry.argtypes = [P, I, P, P, P, I, ctypes.POINTER(P), ctypes.POINTER(I)]
lib.mnx_plugin_open_entry_stream.argtypes = [P, I, P, P, ctypes.POINTER(P), ctypes.POINTER(P), ctypes.POINTER(I)]
lib.mnx_plugin_read_entry_at.argtypes = [P, L, P, I, P, P, ctypes.POINTER(I)]
lib.mnx_plugin_close_entry_stream.argtypes = [P]
lib.mnx_plugin_release.argtypes = [P]
checks = 0


def payload(operation, **kwargs):
    request = dict(operation=operation, hostVersion='3.1.0', minPluginVersion='1.0.0', maxPluginVersion='2.1.999.65535')
    request.update(kwargs)
    return json.dumps(request).encode()


def decode(status, ptr, size):
    assert status == 0, f'Native status {status}'
    try:
        return json.loads(ctypes.string_at(ptr, size.value))
    finally:
        lib.mnx_plugin_release(ptr)


def invoke(operation, cancel=None, **kwargs):
    raw = payload(operation, **kwargs)
    response, size = P(), I()
    return decode(lib.mnx_plugin_request(raw, len(raw), cancel, None, ctypes.byref(response), ctypes.byref(size)), response, size)


def ok(operation, **kwargs):
    global checks
    result = invoke(operation, **kwargs)
    assert not result.get('error') and not result.get('cancelled'), result
    checks += 1
    return result


def bad(operation, **kwargs):
    global checks
    result = invoke(operation, **kwargs)
    assert result.get('error'), result
    checks += 1
    return result


def listing(archive):
    return {e['path']: e for e in ok('open', archivePath=str(archive))['entries']}


def preview(archive, name, content):
    global checks
    raw = payload('read', archivePath=str(archive), entryPath=name, entrySize=len(content))
    response, size = P(), I()
    wanted = min(len(content), 997)
    buffer = ctypes.create_string_buffer(wanted)
    result = decode(lib.mnx_plugin_read_entry(raw, len(raw), None, None, buffer, wanted, ctypes.byref(response), ctypes.byref(size)), response, size)
    assert not result.get('error'), result
    assert result['bytesRead'] == wanted and buffer.raw == content[:wanted]
    raw = payload('openEntryStream', archivePath=str(archive), entryPath=name, entrySize=len(content))
    stream = P()
    result = decode(lib.mnx_plugin_open_entry_stream(raw, len(raw), None, None, ctypes.byref(stream), ctypes.byref(response), ctypes.byref(size)), response, size)
    assert not result.get('error') and stream.value, result
    try:
        for offset in [0, max(0, len(content) - 123), 13, 0, len(content), len(content) + 100]:
            count = I()
            buffer = ctypes.create_string_buffer(197)
            status = lib.mnx_plugin_read_entry_at(stream, offset, buffer, 197, None, None, ctypes.byref(count))
            assert status == 0
            assert buffer.raw[:count.value] == content[offset:offset + 197]
        cancelled = CANCEL(lambda state: 1)
        count = I()
        assert lib.mnx_plugin_read_entry_at(stream, 0, buffer, 197, cancelled, None, ctypes.byref(count)) == 2
        assert count.value == 0
    finally:
        lib.mnx_plugin_close_entry_stream(stream)
    checks += 1


def native_stream_error(archive, name, wrong_size):
    global checks
    raw = payload('openEntryStream', archivePath=str(archive), entryPath=name, entrySize=wrong_size)
    response, size, stream = P(), I(), P()
    result = decode(lib.mnx_plugin_open_entry_stream(raw, len(raw), None, None, ctypes.byref(stream), ctypes.byref(response), ctypes.byref(size)), response, size)
    assert result.get('error') and not stream.value, result
    checks += 1


def run(*args):
    result = subprocess.run(args, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    assert result.returncode == 0, (args, result.returncode, result.stdout.decode(errors='replace'), result.stderr.decode(errors='replace'))
    return result.stdout


assert lib.mnx_plugin_abi_version() == 1
format_info = ok('describe')['format']
assert format_info['version'].startswith('1.1.0.') and format_info['minHostVersion'] == '3.1.0'
ok('negotiate')
with tempfile.TemporaryDirectory(prefix='mnx-vmdk-smoke-') as temporary:
    root = Path(temporary)
    source = root / 'source Ω space'
    source.mkdir()
    (source / 'empty folder').mkdir()
    payload_file = source / 'hello λ.bin'
    content = bytes(range(256)) * 1024 + b'cross grain tail'
    payload_file.write_bytes(content)
    archive = root / 'native.vmdk'
    ok('create', archivePath=str(archive), sources=[str(source)])
    name = source.name + '/' + payload_file.name
    assert listing(archive)[name]['size'] == len(content)
    assert listing(archive)[source.name + '/empty folder']['isDirectory']
    preview(archive, name, content)
    native_stream_error(archive, name, len(content) + 1)
    out = root / 'out.bin'
    ok('extract', archivePath=str(archive), outputs=[dict(entryPath=name, destination=str(out))])
    assert out.read_bytes() == content
    replacement = root / 'replacement.bin'
    replacement.write_bytes(b'replacement content' * 4099)
    ok('replace', archivePath=str(archive), entryPath=name, sources=[str(replacement)])
    preview(archive, name, replacement.read_bytes())
    extra = root / 'added.txt'
    extra.write_bytes(b'added data')
    ok('add', archivePath=str(archive), folder='new directory', sources=[str(extra)])
    ok('delete', archivePath=str(archive), entryPaths=['new directory'])
    assert 'new directory/added.txt' not in listing(archive)
    run('qemu-img', 'check', '-f', 'vmdk', str(archive))
    raw = root / 'oracle.raw'
    run('qemu-img', 'convert', '-f', 'vmdk', '-O', 'raw', str(archive), str(raw))
    oracle = root / 'oracle.bin'
    run('mcopy', '-i', str(raw), '::/' + name, str(oracle))
    assert oracle.read_bytes() == replacement.read_bytes()
    run('fsck.fat', '-n', str(raw))

    # One independent descriptor-backed fixture exercises the multi-file commit.
    descriptor = root / 'flat.vmdk'
    run('qemu-img', 'convert', '-f', 'raw', '-O', 'vmdk', '-o', 'subformat=monolithicFlat', str(raw), str(descriptor))
    preview(descriptor, name, replacement.read_bytes())
    descriptor.write_text(descriptor.read_text().rstrip('\0') + '\n# preserved custom metadata\nddb.mnxNote = "keep me"\n')
    old_name = re.search(r'^RW\s+\d+\s+FLAT\s+"([^"]+)"', descriptor.read_text(), re.M).group(1)
    old_extent = root / old_name
    old_hash = hashlib.sha256(old_extent.read_bytes()).digest()
    preview(descriptor, name, replacement.read_bytes())
    ok('add', archivePath=str(descriptor), folder='descriptor files', sources=[str(extra)])
    preview(descriptor, 'descriptor files/added.txt', extra.read_bytes())
    changed = descriptor.read_text()
    new_name = re.search(r'^RW\s+\d+\s+FLAT\s+"([^"]+)"', changed, re.M).group(1)
    assert new_name != old_name and (root / new_name).exists()
    assert hashlib.sha256(old_extent.read_bytes()).digest() == old_hash
    assert 'ddb.mnxNote = "keep me"' in changed and '# preserved custom metadata' in changed
    bad('extract', archivePath=str(descriptor), outputs=[dict(entryPath=name, destination=str(root / new_name))], overwrite=True)
    descriptor_raw = root / 'descriptor.raw'
    run('qemu-img', 'convert', '-f', 'vmdk', '-O', 'raw', str(descriptor), str(descriptor_raw))
    descriptor_out = root / 'descriptor-out.bin'
    run('mcopy', '-i', str(descriptor_raw), '::/descriptor files/added.txt', str(descriptor_out))
    assert descriptor_out.read_bytes() == extra.read_bytes()

    # Compressed input is a bounded reader; the plugin must advertise read-only.
    compressed = root / 'stream.vmdk'
    run('qemu-img', 'convert', '-f', 'raw', '-O', 'vmdk', '-o', 'subformat=streamOptimized', str(raw), str(compressed))
    response = ok('open', archivePath=str(compressed))
    assert response['availableActions'] == 97
    preview(compressed, name, replacement.read_bytes())
    compressed_before = compressed.read_bytes()
    bad('add', archivePath=str(compressed), sources=[str(extra)])
    assert compressed.read_bytes() == compressed_before

    # Mid-edit cancellation must clean the private copy and preserve the image.
    large = root / 'large.bin'
    large.write_bytes(b'x' * (4 * 1024 * 1024))
    before = archive.read_bytes()
    entered_growth = [False]
    def cancel_after_growth(state):
        grown = any(path.stat().st_size > len(before) + 2 * 65536 for path in root.glob('.mnx-VMDK-*.tmp'))
        entered_growth[0] |= grown
        return grown
    callback = CANCEL(cancel_after_growth)
    result = invoke('add', archivePath=str(archive), sources=[str(large)], cancel=callback)
    assert entered_growth[0] and result.get('cancelled') and archive.read_bytes() == before, result
    assert not list(root.glob('.mnx-VMDK-*.tmp'))

    damaged = root / 'bad-table.vmdk'
    bytes_ = bytearray(before)
    directory = struct.unpack_from('<Q', bytes_, 56)[0] * 512
    struct.pack_into('<I', bytes_, directory, 0)
    damaged.write_bytes(bytes_)
    bad('open', archivePath=str(damaged))
    unsafe = root / 'unsafe.vmdk'
    unsafe.write_text(changed.replace('"' + new_name + '"', '"../outside.vmdk"'))
    bad('open', archivePath=str(unsafe))
    ok('delete', archivePath=str(archive), entryPaths=[source.name])
    assert not listing(archive)
print(f'PASS: one consolidated VMDK smoke, {checks} native groups; qemu-img, mtools and fsck.fat oracles.')

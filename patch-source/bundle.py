import struct
from pathlib import Path

MARKER = bytes.fromhex('8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae')

def read_bundle(path):
    data = bytearray(Path(path).read_bytes())
    marker = data.find(MARKER)
    assert marker >= 8, 'Not a .NET single-file bundle'
    start = struct.unpack_from('<q', data, marker - 8)[0]
    major, minor, count = struct.unpack_from('<III', data, start)
    pos = start + 12
    def string():
        nonlocal pos
        length = shift = 0
        while True:
            b = data[pos]; pos += 1
            length |= (b & 127) << shift
            if not b & 128: break
            shift += 7
        result = bytes(data[pos:pos+length]).decode('utf-8'); pos += length
        return result
    bundle_id = string()
    if major >= 2: pos += 40
    entries = []
    for _ in range(count):
        entry_pos = pos
        offset, size = struct.unpack_from('<qq', data, pos); pos += 16
        compressed = 0
        if major >= 6:
            compressed = struct.unpack_from('<q', data, pos)[0]; pos += 8
        kind = data[pos]; pos += 1
        name = string()
        entries.append(dict(name=name, offset=offset, size=size, compressed=compressed, kind=kind, entry_pos=entry_pos))
    return data, major, entries

if __name__ == '__main__':
    import sys, zlib
    source = Path(sys.argv[1])
    data, major, entries = read_bundle(source)
    if sys.argv[2] == 'inspect':
        print('bundle version', major, 'entries', len(entries))
        for entry in entries:
            if entry['name'].startswith(('ModShardLauncher.', 'Serilog')): print(entry)
    elif sys.argv[2] == 'extract':
        dest = Path(sys.argv[3]).resolve(); dest.mkdir(parents=True, exist_ok=True)
        for entry in entries:
            path = (dest / entry['name']).resolve()
            assert path.is_relative_to(dest)
            path.parent.mkdir(parents=True, exist_ok=True)
            raw = data[entry['offset']:entry['offset']+(entry['compressed'] or entry['size'])]
            if entry['compressed']: raw = zlib.decompress(raw, -15)
            assert len(raw) == entry['size']
            path.write_bytes(raw)
        print('Extracted', len(entries), 'bundle entries')
    elif sys.argv[2] == 'patch':
        import base64
        import hashlib
        gui = '--windows-gui' in sys.argv[5:]
        positional = [arg for arg in sys.argv[5:] if arg != '--windows-gui']
        payload = Path(sys.argv[3]).read_bytes()
        target_name = positional[0] if positional else 'ModShardLauncher.dll'
        entry = next(e for e in entries if e['name'] == target_name)
        offset = len(data)
        data.extend(payload)
        struct.pack_into('<qq', data, entry['entry_pos'], offset, len(payload))
        if major >= 6: struct.pack_into('<q', data, entry['entry_pos']+16, 0)
        # Extraction-mode apphosts reuse files by bundle ID. Each payload needs its own.
        marker = data.index(MARKER)
        header = struct.unpack_from('<q', data, marker-8)[0]
        id_length = data[header+12]
        if not 1 <= id_length <= 43:
            raise ValueError('Unsupported bundle ID length')
        if gui:
            pe_header = struct.unpack_from('<I', data, 0x3c)[0]
            if data[pe_header:pe_header+4] != b'PE\0\0':
                raise ValueError('Expected a Windows PE apphost')
            optional_header = pe_header + 24
            subsystem = optional_header + 68
            struct.pack_into('<H', data, subsystem, 2)  # IMAGE_SUBSYSTEM_WINDOWS_GUI
        digest = hashlib.sha256(data).digest()
        bundle_id = base64.urlsafe_b64encode(digest).rstrip(b'=')[:id_length]
        data[header+13:header+13+id_length] = bundle_id
        dest = Path(sys.argv[4]); dest.write_bytes(data)
        check, _, updated = read_bundle(dest)
        target = next(e for e in updated if e['name'] == entry['name'])
        assert bytes(check[target['offset']:target['offset']+target['size']]) == payload
        print('Patched bundled DLL and verified payload:', dest)

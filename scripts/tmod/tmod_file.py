"""Read the pinned tModLoader 2026.10 .tmod format for AOT input binding.

Format: tModLoader commit 666f69962d3bdffde54fc14025f02634965b4e7c,
patches/tModLoader/Terraria/ModLoader/Core/TmodFile.cs (Save/Read/GetStream); the 2026.10 release
only adds the `libraryMod` Info flag tag.
Derived packages are unsigned local copies; this never claims signature authenticity.
"""
import hashlib
from io import BytesIO
import struct
import zlib
from pathlib import Path

# The tModLoader release this port is built from (NxFix input, base mod set, AOT objects).
PORT_LOADER_VERSION = '2026.10.3.1'


def loader_version_problem(loader_version):
    """Why this port's tModLoader would skip a package built with `loader_version`, or None.

    Mirrors ModOrganizer.SelectVersionToLoad: a package built for a newer tModLoader (by
    year.month) is skipped, and so is one from before tModLoader 1.4.4 (SocialBrowserModule
    .GetBrowserVersionNumber below 2023.3.85 is 1.4.3 or 1.4.4-Transitive). Older 1.4.4 packages
    load; members they use that the port's loader no longer has fail only when that code runs
    (the hook scanner lists them as missing_members).
    """
    version = tuple(int(part) for part in loader_version.split('.'))
    port = tuple(int(part) for part in PORT_LOADER_VERSION.split('.'))
    if version[:2] > port[:2]:
        return f'built for tModLoader {loader_version}, newer than this port\'s {PORT_LOADER_VERSION}'
    if version < (2023, 3, 85):
        return f'built for tModLoader {loader_version}, before tModLoader 1.4.4'
    return None


def _take(stream, size, end):
    if size < 0 or size > end - stream.tell():
        raise ValueError('Invalid .tmod field length')
    data = stream.read(size)
    if len(data) != size:
        raise ValueError('Truncated .tmod')
    return data


def _text(stream, end):
    length = 0
    for shift in range(0, 35, 7):
        byte = _take(stream, 1, end)[0]
        if shift == 28 and byte > 7:
            raise ValueError('Invalid .tmod string length')
        length |= (byte & 0x7f) << shift
        if not byte & 0x80:
            return _take(stream, length, end).decode('utf-8')
    raise ValueError('Invalid .tmod string length')


def _encoded_text(text):
    data = text.encode('utf-8')
    length = len(data)
    prefix = bytearray()
    while length >= 0x80:
        prefix.append((length & 0x7f) | 0x80)
        length >>= 7
    prefix.append(length)
    return bytes(prefix) + data


def _directory(stream, total):
    if _take(stream, 4, total) != b'TMOD':
        raise ValueError('Not a .tmod container')
    loader_version = _text(stream, total)
    if tuple(map(int, loader_version.split('.'))) < (0, 11):
        raise ValueError('Legacy .tmod containers are not supported')
    expected_hash = _take(stream, 20, total)
    _take(stream, 256, total)
    data_length = struct.unpack('<i', _take(stream, 4, total))[0]
    start = stream.tell()
    if data_length != total - start:
        raise ValueError('Incorrect .tmod data length')
    if hashlib.file_digest(stream, 'sha1').digest() != expected_hash:
        raise ValueError('Incorrect .tmod content hash')
    stream.seek(start)
    name, version = _text(stream, total), _text(stream, total)
    count = struct.unpack('<i', _take(stream, 4, total))[0]
    if count < 0 or count > (total - stream.tell()) // 9:
        raise ValueError('Invalid .tmod member count')
    entries = {}
    offset = 0
    for _ in range(count):
        entry = _text(stream, total)
        length, stored = struct.unpack('<ii', _take(stream, 8, total))
        if entry in entries or length < 0 or stored < 0:
            raise ValueError('Invalid or duplicate .tmod member')
        entries[entry] = (offset, length, stored)
        offset += stored
    data_start = stream.tell()
    if data_start + offset != total:
        raise ValueError('Incorrect .tmod member data extent')
    return entries, data_start, {'name': name, 'version': version,
                               'loader_version': loader_version, 'content_sha1': expected_hash.hex()}


def extract_tmod_member(path, member):
    """Verify the complete content hash and return one exact uncompressed member."""
    path = Path(path)
    with path.open('rb') as stream:
        total = path.stat().st_size
        entries, data_start, info = _directory(stream, total)
        offset, length, stored = entries[member]
        stream.seek(data_start + offset)
        data = _take(stream, stored, total)
        if length != stored:
            decoder = zlib.decompressobj(-15)
            data = decoder.decompress(data, length + 1)
            if not decoder.eof or decoder.unused_data or decoder.unconsumed_tail:
                raise ValueError('Invalid .tmod deflate stream')
        if len(data) != length:
            raise ValueError('Incorrect .tmod uncompressed member size')
        return data, dict(info, member=member, member_sha256=hashlib.sha256(data).hexdigest(),
                          member_bytes=length)


def iter_tmod_members(path, suffix):
    """Verify the content hash once, then yield (name, exact uncompressed bytes) for every member
    whose name ends with `suffix` (extract_tmod_member re-hashes the whole package per call)."""
    path = Path(path)
    with path.open('rb') as stream:
        total = path.stat().st_size
        entries, data_start, _ = _directory(stream, total)
        for name, (offset, length, stored) in entries.items():
            if not name.endswith(suffix):
                continue
            stream.seek(data_start + offset)
            data = _take(stream, stored, total)
            if length != stored:
                decoder = zlib.decompressobj(-15)
                data = decoder.decompress(data, length + 1)
                if not decoder.eof or decoder.unused_data or decoder.unconsumed_tail:
                    raise ValueError('Invalid .tmod deflate stream: ' + name)
            if len(data) != length:
                raise ValueError('Incorrect .tmod uncompressed member size: ' + name)
            yield name, data



def replace_tmod_member(path, member, data, output):
    """Write a new unsigned package, retaining every other member's stored bytes."""
    replace_tmod_members(path, {member: data}, output)


def replace_tmod_members(path, replacements, output, drop=()):
    """Write a new unsigned package: new bytes for the named members, the dropped members gone,
    every other member's stored bytes retained. `output` may be `path` (written via a sibling)."""
    path, output = Path(path), Path(output)
    dropped = set(drop)
    with path.open('rb') as source:
        total = path.stat().st_size
        entries, data_start, info = _directory(source, total)
        for member in list(replacements) + list(dropped):
            if member not in entries:
                raise KeyError(member)
        encoded = {}
        for name, data in replacements.items():
            compressor = zlib.compressobj(wbits=-15)  # a flushed compressor cannot take another member
            compressed = compressor.compress(data) + compressor.flush()
            encoded[name] = compressed if len(compressed) < len(data) else data
        kept = [name for name in entries if name not in dropped]
        directory = bytearray(_encoded_text(info['name']) + _encoded_text(info['version']))
        directory.extend(struct.pack('<i', len(kept)))
        stored_total = 0
        for name in kept:
            _, length, stored = entries[name]
            if name in encoded:
                length, stored = len(replacements[name]), len(encoded[name])
            directory.extend(_encoded_text(name))
            directory.extend(struct.pack('<ii', length, stored))
            stored_total += stored
        temporary = output.with_name(output.name + '.replacing') if output == path else output
        if temporary.exists():
            temporary.unlink()
        with temporary.open('xb') as target:
            target.write(b'TMOD' + _encoded_text(info['loader_version']))
            hash_offset = target.tell()
            target.write(bytes(20 + 256))
            target.write(struct.pack('<i', len(directory) + stored_total))
            digest = hashlib.sha1()

            def emit(chunk):
                target.write(chunk)
                digest.update(chunk)

            emit(directory)
            for name, (offset, _, stored) in entries.items():
                if name in dropped:
                    continue
                if name in encoded:
                    emit(encoded[name])
                else:
                    source.seek(data_start + offset)
                    remaining = stored
                    while remaining:
                        chunk = _take(source, min(remaining, 1024 * 1024), total)
                        emit(chunk)
                        remaining -= len(chunk)
            target.seek(hash_offset)
            target.write(digest.digest())
        if output == path:
            temporary.replace(output)
    return output


# BuildProperties.Info tags by payload kind (tML TmodFile.BuildProperties.ToBytes/Read).
LIST_TAGS = {'dllReferences', 'modReferences', 'weakReferences', 'sortAfter', 'sortBefore'}
STRING_TAGS = {'author', 'version', 'displayName', 'homepage', 'description',
               'eacPath', 'buildVersion', 'modSource'}
FLAG_TAGS = {'noCompile': ('noCompile', True), '!playableOnPreview': ('playableOnPreview', False),
             'translationMod': ('translationMod', True), '!hideCode': ('hideCode', False),
             '!hideResources': ('hideResources', False), 'includeSource': ('includeSource', True),
             'libraryMod': ('libraryMod', True)}


def read_tmod_info(path):
    """Read the pinned BuildProperties.Info tag stream, without executing mod code."""
    data, package = extract_tmod_member(path, 'Info')
    stream = BytesIO(data)
    properties = {tag: [] for tag in LIST_TAGS}
    properties.update(name=package['name'], version=package['version'],
                      loader_version=package['loader_version'], side=0,
                      noCompile=False, playableOnPreview=True, translationMod=False,
                      hideCode=True, hideResources=True, includeSource=False, libraryMod=False)
    seen = set()
    while True:
        tag = _text(stream, len(data))
        if not tag:
            if stream.tell() != len(data):
                raise ValueError('Trailing data in .tmod Info')
            break
        if tag in seen:
            raise ValueError('Duplicate .tmod Info tag: ' + tag)
        seen.add(tag)
        if tag in LIST_TAGS:
            while True:
                value = _text(stream, len(data))
                if not value:
                    break
                properties[tag].append(value)
        elif tag in STRING_TAGS:
            properties[tag] = _text(stream, len(data))
        elif tag == 'side':
            properties[tag] = _take(stream, 1, len(data))[0]
            if properties[tag] not in range(4):
                raise ValueError('Unknown .tmod ModSide')
        elif tag in FLAG_TAGS:
            key, value = FLAG_TAGS[tag]
            properties[key] = value
        else:
            raise ValueError('Unsupported .tmod Info tag: ' + tag)
    if properties['version'] != package['version']:
        raise ValueError('.tmod Info version differs from container version')
    return properties


def strip_tmod_info_value(data, tag, value):
    """Rewrite an Info tag stream without `value` from the list tag `tag`, keeping the rest as is."""
    if tag not in LIST_TAGS:
        raise ValueError('Not a .tmod Info list tag: ' + tag)
    stream = BytesIO(data)
    out = bytearray()
    stripped = False
    while True:
        name = _text(stream, len(data))
        if not name:
            if stream.tell() != len(data):
                raise ValueError('Trailing data in .tmod Info')
            break
        if name in LIST_TAGS:
            out.extend(_encoded_text(name))
            while True:
                item = _text(stream, len(data))
                if not item:
                    break
                if name == tag and item == value:
                    stripped = True
                    continue
                out.extend(_encoded_text(item))
            out.extend(_encoded_text(''))
        elif name in STRING_TAGS:
            out.extend(_encoded_text(name) + _encoded_text(_text(stream, len(data))))
        elif name == 'side':
            out.extend(_encoded_text(name) + _take(stream, 1, len(data)))
        elif name in FLAG_TAGS:
            out.extend(_encoded_text(name))
        else:
            raise ValueError('Unsupported .tmod Info tag: ' + name)
    out.extend(_encoded_text(''))
    if not stripped:
        raise ValueError(f'No {tag} value {value} in .tmod Info')
    return bytes(out)

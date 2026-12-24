"""BC7-compress the large textures of a .tmod package.

Fargo's Souls 2.0 ships 2,691 textures that tModLoader decodes to 495 MB of RGBA8, and on the Switch
every one of them sits in the same newlib heap as Mesa's buffers (hardware runs 10 and 11 died there
at ~95% use with 85 MB free in ~20,000 fragments). BC7 is a quarter of the size, 1 byte per pixel,
and measured 47 dB PSNR with 0.08% of pixels off by more than 8/255 on all of Souls' textures.
Each texture is decoded again after encoding and stays uncompressed when its PSNR is below
`min_psnr` (40 dB): about a dozen of Souls' 686 candidates, 10 MB, mostly pixel art with hard edges.

A `.rawimg` member is `<i32 version=1><i32 width><i32 height>` then width*height*4 premultiplied
RGBA bytes (tModLoader's ImageIO.ReadRaw). Textures of at least `min_bytes` decoded bytes are
rewritten as version 2: `<i32 2><i32 width><i32 height><i32 payload length>` then the BC7 blocks
of the width x height image (ceil(w/4) * ceil(h/4) * 16 bytes, the last block row/column padded by
edge replication; the texture keeps its real size). NxFix patch 29 (TextureFormatPatch.cs) teaches
ReadRaw and RawImgReader to read version 2 into a Bc7EXT texture. Smaller textures stay version 1:
they are the pixel art where block compression shows, and 2,356 of them total only 68 MB.

Needs `etcpak` (SIMD BC7 encoder, deterministic for a given input), `texture2ddecoder` (the quality
check's decoder) and `numpy`: pip install etcpak texture2ddecoder numpy
"""
import math
import struct
import sys

from tmod_file import iter_tmod_members, replace_tmod_members

DEFAULT_MIN_BYTES = 64 * 1024
DEFAULT_MIN_PSNR = 40.0
RAWIMG_V1 = 1
RAWIMG_BC7 = 2


def _modules():
    try:
        import etcpak
        import numpy
        import texture2ddecoder
    except ImportError as error:
        raise SystemExit(f'texture compression needs etcpak, texture2ddecoder and numpy ({error.name} is '
                         'missing): pip install etcpak texture2ddecoder numpy '
                         '(or pass --bc7-min-bytes 0 to leave textures uncompressed)') from None
    return etcpak, numpy, texture2ddecoder


def bc7_size(width, height):
    return -(-width // 4) * -(-height // 4) * 16


def _pad_to_blocks(rgba, width, height):
    """Edge-replicate to a multiple of 4 in both directions; returns (bytes, padded w, padded h)."""
    padded_width, padded_height = -(-width // 4) * 4, -(-height // 4) * 4
    if (padded_width, padded_height) == (width, height):
        return rgba, width, height
    stride = width * 4
    rows = []
    for y in range(height):
        row = rgba[y * stride:(y + 1) * stride]
        rows.append(row + row[-4:] * (padded_width - width))
    rows.extend([rows[-1]] * (padded_height - height))
    return b''.join(rows), padded_width, padded_height


def psnr(rgba, decoded, numpy, width, height):
    """PSNR of what reaches the screen: the largest per-channel error of a pixel, colour weighted by
    alpha unless the image is premultiplied (every colour channel <= alpha), where the stored colour
    already is the blended contribution. 99.0 for an exact match."""
    original = numpy.frombuffer(rgba, numpy.uint8).reshape(height, width, 4).astype(numpy.int16)
    error = numpy.abs(original - decoded)
    if not (original[..., :3].max(axis=-1) <= original[..., 3]).all():
        error[..., :3] = error[..., :3] * original[..., 3:4] // 255
    worst = error.max(axis=-1).astype(numpy.float64)
    mean_square = float((worst * worst).sum()) / (width * height)
    return 99.0 if mean_square == 0 else 10 * math.log10(255 * 255 / mean_square)


def encode_bc7(rgba, width, height, min_psnr=DEFAULT_MIN_PSNR):
    """BC7 blocks for width x height RGBA bytes, padded to whole blocks; None when the decoded
    result is below min_psnr."""
    etcpak, numpy, texture2ddecoder = _modules()
    padded, padded_width, padded_height = _pad_to_blocks(rgba, width, height)
    blocks = etcpak.compress_bc7(padded, padded_width, padded_height)
    if len(blocks) != bc7_size(width, height):
        raise ValueError(f'BC7 encoder returned {len(blocks)} bytes for {width}x{height}')
    bgra = numpy.frombuffer(texture2ddecoder.decode_bc7(blocks, padded_width, padded_height),
                            numpy.uint8).reshape(padded_height, padded_width, 4)
    decoded = bgra[:height, :width][..., [2, 1, 0, 3]].astype(numpy.int16)
    return blocks if psnr(rgba, decoded, numpy, width, height) >= min_psnr else None


def compress_package(path, output, min_bytes=DEFAULT_MIN_BYTES, min_psnr=DEFAULT_MIN_PSNR):
    """Write `output` (may be `path`) with every version-1 .rawimg of >= min_bytes decoded bytes
    rewritten as BC7 unless that falls below min_psnr. Returns a summary dict; the package is
    untouched when nothing qualifies."""
    replacements = {}
    before = after = 0
    seen = 0
    kept_for_quality = []
    for name, data in iter_tmod_members(path, '.rawimg'):
        if len(data) < 12:
            raise ValueError(f'{name}: truncated .rawimg header')
        version, width, height = struct.unpack_from('<iii', data)
        if version != RAWIMG_V1:
            continue  # already converted, or a version this pass does not know
        if width <= 0 or height <= 0 or len(data) != 12 + width * height * 4:
            raise ValueError(f'{name}: .rawimg size {len(data)} does not match {width}x{height}')
        seen += 1
        decoded = width * height * 4
        if decoded < min_bytes:
            continue
        blocks = encode_bc7(data[12:], width, height, min_psnr)
        if blocks is None:
            kept_for_quality.append(name)
            continue
        replacements[name] = struct.pack('<iiii', RAWIMG_BC7, width, height, len(blocks)) + blocks
        before += decoded
        after += len(blocks)
    if replacements:
        replace_tmod_members(path, replacements, output)
    return {'images': seen, 'compressed': len(replacements), 'decoded_bytes_before': before,
            'bc7_bytes_after': after, 'kept_uncompressed_for_quality': kept_for_quality}


def main():
    if len(sys.argv) not in (3, 4, 5):
        raise SystemExit('usage: texture_compress.py <in.tmod> <out.tmod> [min_bytes [min_psnr]]')
    min_bytes = int(sys.argv[3]) if len(sys.argv) >= 4 else DEFAULT_MIN_BYTES
    min_psnr = float(sys.argv[4]) if len(sys.argv) == 5 else DEFAULT_MIN_PSNR
    result = compress_package(sys.argv[1], sys.argv[2], min_bytes, min_psnr)
    kept = result.pop('kept_uncompressed_for_quality')
    print(result, f'kept uncompressed for quality: {len(kept)}')
    for name in kept:
        print('  ', name)


if __name__ == '__main__':
    main()

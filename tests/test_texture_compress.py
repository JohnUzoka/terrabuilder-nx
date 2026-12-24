"""BC7 texture compression: the cases where block compression and the quality gate can go wrong."""
import struct
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts" / "tmod"))

try:
    import etcpak  # noqa: F401
    import numpy
    import texture2ddecoder  # noqa: F401
    HAVE_ENCODER = True
except ImportError:
    HAVE_ENCODER = False

import tmod_file
import texture_compress


def rgba(width, height, pixel):
    return b"".join(bytes(pixel(x, y)) for y in range(height) for x in range(width))


def smooth(x, y):
    return (x * 3 % 256, y * 2 % 256, (x + y) % 256, 255)


def noise(x, y):
    state = (x * 73856093 ^ y * 19349663) & 0xFFFFFFFF
    state = (state * 1664525 + 1013904223) & 0xFFFFFFFF
    return (state & 255, state >> 8 & 255, state >> 16 & 255, 255)


@unittest.skipUnless(HAVE_ENCODER, "needs etcpak, texture2ddecoder and numpy")
class EncodeBc7Tests(unittest.TestCase):
    def test_size_counts_partial_blocks(self):
        # FNA hands the whole array to the driver, which expects ceil(w/4)*ceil(h/4) blocks.
        for width, height in ((64, 64), (590, 93), (5, 7), (1, 1)):
            blocks = texture_compress.encode_bc7(rgba(width, height, smooth), width, height, min_psnr=0.0)
            self.assertEqual(len(blocks), texture_compress.bc7_size(width, height))

    def test_odd_size_keeps_edge_pixels(self):
        # Padding replicates the edge; the visible rightmost column must survive the round trip.
        width, height = 37, 21
        source = rgba(width, height, smooth)
        blocks = texture_compress.encode_bc7(source, width, height, min_psnr=0.0)
        padded_width, padded_height = 40, 24
        bgra = numpy.frombuffer(texture2ddecoder.decode_bc7(blocks, padded_width, padded_height), numpy.uint8)
        decoded = bgra.reshape(padded_height, padded_width, 4)[:height, :width][..., [2, 1, 0, 3]].astype(int)
        original = numpy.frombuffer(source, numpy.uint8).reshape(height, width, 4).astype(int)
        self.assertLess(abs(decoded[:, -1] - original[:, -1]).max(), 12)
        self.assertLess(abs(decoded[-1] - original[-1]).max(), 12)

    def test_gate_keeps_what_bc7_cannot_represent(self):
        self.assertIsNotNone(texture_compress.encode_bc7(rgba(64, 64, smooth), 64, 64))
        self.assertIsNone(texture_compress.encode_bc7(rgba(64, 64, noise), 64, 64))


def write_tmod(path, members):
    """A minimal valid unsigned package: Info-less, only what iter/replace_tmod_members read."""
    import hashlib
    directory = bytearray(tmod_file._encoded_text("T") + tmod_file._encoded_text("1.0") + struct.pack("<i", len(members)))
    body = bytearray()
    for name, data in members.items():
        directory += tmod_file._encoded_text(name) + struct.pack("<ii", len(data), len(data))
        body += data
    payload = bytes(directory) + bytes(body)
    head = b"TMOD" + tmod_file._encoded_text("2026.10.3.1")
    path.write_bytes(head + hashlib.sha1(payload).digest() + bytes(256) + struct.pack("<i", len(payload)) + payload)


@unittest.skipUnless(HAVE_ENCODER, "needs etcpak, texture2ddecoder and numpy")
class CompressPackageTests(unittest.TestCase):
    def test_only_large_valid_images_change_and_the_package_stays_valid(self):
        big, small = 128, 16
        members = {
            "a/big.rawimg": struct.pack("<iii", 1, big, big) + rgba(big, big, smooth),
            "a/small.rawimg": struct.pack("<iii", 1, small, small) + rgba(small, small, smooth),
            "a/noise.rawimg": struct.pack("<iii", 1, big, big) + rgba(big, big, noise),
            "lib/code.dll": b"MZ" + bytes(range(200)),
        }
        with tempfile.TemporaryDirectory() as folder:
            source, output = Path(folder, "in.tmod"), Path(folder, "out.tmod")
            write_tmod(source, members)
            result = texture_compress.compress_package(source, output, min_bytes=4096)
            self.assertEqual(result["compressed"], 1)
            self.assertEqual(result["kept_uncompressed_for_quality"], ["a/noise.rawimg"])
            changed = dict(tmod_file.iter_tmod_members(output, ""))
            self.assertEqual(changed["a/small.rawimg"], members["a/small.rawimg"])
            self.assertEqual(changed["a/noise.rawimg"], members["a/noise.rawimg"])
            self.assertEqual(changed["lib/code.dll"], members["lib/code.dll"])
            version, width, height, length = struct.unpack_from("<iiii", changed["a/big.rawimg"])
            self.assertEqual((version, width, height, length), (2, big, big, texture_compress.bc7_size(big, big)))
            self.assertEqual(len(changed["a/big.rawimg"]), 16 + length)

    def test_nothing_to_do_leaves_the_package_alone(self):
        members = {"a/small.rawimg": struct.pack("<iii", 1, 8, 8) + rgba(8, 8, smooth)}
        with tempfile.TemporaryDirectory() as folder:
            source, output = Path(folder, "in.tmod"), Path(folder, "out.tmod")
            write_tmod(source, members)
            self.assertEqual(texture_compress.compress_package(source, output)["compressed"], 0)
            self.assertFalse(output.exists())


class ReplaceMembersTests(unittest.TestCase):
    def test_several_replacements_in_one_call(self):
        # One flushed zlib compressor cannot take a second member.
        members = {f"m{i}": bytes([i]) * 4000 for i in range(3)}
        with tempfile.TemporaryDirectory() as folder:
            source, output = Path(folder, "in.tmod"), Path(folder, "out.tmod")
            write_tmod(source, members)
            replacement = {name: bytes([9]) * 5000 for name in members}
            tmod_file.replace_tmod_members(source, replacement, output)
            self.assertEqual(dict(tmod_file.iter_tmod_members(output, "")), replacement)


if __name__ == "__main__":
    unittest.main()

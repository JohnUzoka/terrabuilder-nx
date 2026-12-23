"""The user-owned Terraria PNG must keep its colours and transparency in the NRO JPEG."""
import struct
import tempfile
import unittest
import zlib
from pathlib import Path

from scripts.tmod.launcher.native_assets import encode_jpeg, write_terraria_icon


def chunk(kind, data):
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))


def rgba(x, y):
    return ((13 * x + 7 * y) & 255, (3 * x + 19 * y) & 255,
            (23 * x + 5 * y) & 255, (0, 64, 128, 255)[(x + y) % 4])


class TerrariaIconTests(unittest.TestCase):
    def test_all_png_filters_preserve_box_averaged_colour_over_black(self):
        # A synthetic RGBA image exercises transparent fringes, alpha, all five PNG
        # filters, row boundaries and 2x2 downsampling. No game files or image libraries.
        filtered = bytearray()
        previous = bytes(512 * 4)
        for y in range(512):
            row = bytes(c for x in range(512) for c in rgba(x, y))
            kind = y % 5
            filtered.append(kind)
            for i, value in enumerate(row):
                left = row[i - 4] if i >= 4 else 0
                above = previous[i]
                corner = previous[i - 4] if i >= 4 else 0
                if kind == 4:
                    p = left + above - corner
                    predictor = min((left, above, corner), key=lambda c: abs(p - c))
                else:
                    predictor = (0, left, above, (left + above) // 2)[kind]
                filtered.append((value - predictor) & 255)
            previous = row
        png = (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 512, 512, 8, 6, 0, 0, 0))
               + chunk(b"IDAT", zlib.compress(filtered)) + chunk(b"IEND", b""))
        expected = []
        for y in range(0, 512, 2):
            for x in range(0, 512, 2):
                block = [rgba(x + dx, y + dy) for dy in (0, 1) for dx in (0, 1)]
                expected.append(tuple((sum(p[c] * p[3] for p in block) + 510) // 1020 for c in range(3)))
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "Terraria.png").write_bytes(png)
            out = write_terraria_icon(root, root / "icon.jpg")
            self.assertEqual(out.read_bytes(), encode_jpeg(256, 256, expected))


if __name__ == "__main__":
    unittest.main()

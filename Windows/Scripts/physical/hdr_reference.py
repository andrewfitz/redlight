"""Generate the physical kit's Rec.2020/PQ RGB reference image."""

import struct
import zlib


def png_chunk(kind, data):
    return (struct.pack(">I", len(data)) + kind + data
            + struct.pack(">I", zlib.crc32(kind + data)))


def pq_code(nits):
    """Encode a channel luminance with the SMPTE ST 2084 inverse EOTF."""
    m1 = 2610 / 16384
    m2 = 2523 / 32
    c1 = 3424 / 4096
    c2 = 2413 / 128
    c3 = 2392 / 128
    value = (nits / 10000) ** m1
    return round(((c1 + c2 * value) / (1 + c3 * value)) ** m2 * 65535)


def reference_png():
    width, height = 720, 264
    neutral_nits = (0, 1, 20, 100, 203, 400, 600, 1000)
    neutral = [(nits,) * 3 for nits in neutral_nits]
    colors = [
        (120, 0, 0), (0, 120, 0), (0, 0, 120), (120, 120, 0),
        (120, 0, 120), (0, 120, 120), (400, 160, 80), (80, 180, 400),
    ]

    def pixel(rgb):
        return struct.pack(">3H", *(pq_code(value) for value in rgb))

    background = pixel((180, 180, 180))

    def row(patches):
        return b"\x00" + background * 27 + b"".join(
            pixel(patch) * 72 + background * 14 for patch in patches
        ) + background * 5

    blank = b"\x00" + background * width
    pixels = blank * 24 + row(neutral) * 96 + blank * 24 + row(colors) * 96 + blank * 24
    return (b"\x89PNG\r\n\x1a\n"
            + png_chunk(b"IHDR", struct.pack(">2I5B", width, height, 16, 2, 0, 0, 0))
            # ITU-T H.273: BT.2020 primaries, ST 2084, RGB, full range.
            + png_chunk(b"cICP", bytes((9, 16, 0, 1)))
            + png_chunk(b"IDAT", zlib.compress(pixels, level=9))
            + png_chunk(b"IEND", b""))

#!/usr/bin/env python3
"""Regenerate offline wire fixtures using a Little CMS RGB display envelope."""

import argparse
import ctypes as c
from ctypes.util import find_library
from pathlib import Path
import struct


def create_fixture(lcms, destination, version, with_identity_luts):
    profile = lcms.cmsCreate_sRGBProfile()
    if not profile:
        raise OSError("Little CMS could not create the display profile")
    try:
        lcms.cmsSetProfileVersion(profile, version)
        luminance = struct.pack(">4s4xiii", b"XYZ ", 0, 450 << 16, 0)
        mhc2 = struct.pack(">4s4x7I", b"MHC2", 2 if with_identity_luts else 0,
                           8192, 880 << 16, 0,
                           *([36, 36, 36] if with_identity_luts else [0, 0, 0]))
        if with_identity_luts:
            mhc2 += struct.pack(">4s4x2I", b"sf32", 0, 1 << 16)
        for name, data in ((b"lumi", luminance), (b"MHC2", mhc2)):
            if not lcms.cmsWriteRawTag(profile, int.from_bytes(name, "big"), data, len(data)):
                raise OSError(f"Little CMS could not write {name!r}")
        if not lcms.cmsSaveProfileToFile(profile, bytes(destination)):
            raise OSError(f"Little CMS could not save {destination}")
    finally:
        lcms.cmsCloseProfile(profile)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--lcms", default=find_library("lcms2"), help="Path to the Little CMS shared library")
    options = parser.parse_args()
    if not options.lcms:
        parser.error("Little CMS is required to regenerate the fixtures")
    lcms = c.CDLL(options.lcms)
    lcms.cmsCreate_sRGBProfile.restype = c.c_void_p
    lcms.cmsSetProfileVersion.argtypes = [c.c_void_p, c.c_double]
    lcms.cmsWriteRawTag.argtypes = [c.c_void_p, c.c_uint, c.c_char_p, c.c_uint]
    lcms.cmsSaveProfileToFile.argtypes = [c.c_void_p, c.c_char_p]
    lcms.cmsCloseProfile.argtypes = [c.c_void_p]
    directory = Path(__file__).resolve().parent
    create_fixture(lcms, directory / "offline-icc-v2.icc", 2.4, False)
    create_fixture(lcms, directory / "offline-icc-v4.icc", 4.3, True)


if __name__ == "__main__":
    main()

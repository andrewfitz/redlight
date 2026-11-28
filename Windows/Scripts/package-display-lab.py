#!/usr/bin/env python3
"""Build the architecture-specific offline Stage 0A display kits or diagnostic add-ons."""

import argparse
import hashlib
import json
from pathlib import Path
import struct
import tempfile
import zipfile


WINDOWS = Path(__file__).resolve().parents[1]
ARCHITECTURES = {
    "arm64": ("aarch64", 0xAA64),
    "x64": ("x86_64", 0x8664),
}
PROBES = {
    "DisplayLab": "redlight-display-lab.exe",
    "OverlayLab": "redlight-overlay-lab.exe",
}
RAMP_FILES = {
    "identity.ramp", "day.ramp", "sunset.ramp", "warm.ramp", "night.ramp",
    "late.ramp", "minimum-white-point.ramp", "pure-red.ramp", "invert.ramp",
    "invert-late.ramp", "extreme.ramp",
}


def read_pe(path, machine):
    data = path.read_bytes()
    if data[:2] != b"MZ" or len(data) < 64:
        raise ValueError(f"{path}: missing DOS header")
    offset = struct.unpack_from("<I", data, 60)[0]
    if offset < 64 or offset + 26 > len(data) or data[offset:offset + 4] != b"PE\0\0":
        raise ValueError(f"{path}: invalid PE header")
    actual, sections, _, _, _, optional_size, flags = struct.unpack_from("<HHIIIHH", data, offset + 4)
    if actual != machine:
        raise ValueError(f"{path}: PE machine 0x{actual:04x}, expected 0x{machine:04x}")
    optional_end = offset + 24 + optional_size
    if (optional_size < 112 or not sections or optional_end + 40 * sections > len(data)
            or data[offset + 24:offset + 26] != b"\x0b\x02"
            or not flags & 0x0002 or flags & 0x2000):
        raise ValueError(f"{path}: expected a 64-bit PE executable")
    return data


def rgb(value, maximum):
    return (isinstance(value, list) and len(value) == 3
            and all(type(channel) is int and 0 <= channel <= maximum for channel in value))


def read_fixtures(directory):
    manifest_bytes = (directory / "manifest.json").read_bytes()
    manifest = json.loads(manifest_bytes)
    schema = {
        "schemaVersion": 1, "byteOrder": "little-endian", "bytesPerSample": 2,
        "channels": ["red", "green", "blue"], "samplesPerChannel": 256,
        "calibration": "identity",
    }
    if any(manifest.get(key) != value for key, value in schema.items()):
        raise ValueError("unexpected RGB ramp fixture schema")
    patches = {}
    for patch in manifest["patches"]:
        name, channels = patch["name"], patch["inputRGB8"]
        if name in patches or not rgb(channels, 255):
            raise ValueError(f"invalid input RGB patch {name}")
        patches[name] = channels
    if not patches:
        raise ValueError("missing RGB patches")
    ramps = manifest["ramps"]
    if len(ramps) != len(RAMP_FILES) or {ramp["file"] for ramp in ramps} != RAMP_FILES:
        raise ValueError("unexpected set of RGB ramp files in manifest")
    if {path.name for path in directory.glob("*.ramp")} != RAMP_FILES:
        raise ValueError("unexpected set of RGB ramp files on disk")

    files = {"fixtures/manifest.json": manifest_bytes}
    for ramp in ramps:
        filename = ramp["file"]
        data = (directory / filename).read_bytes()
        if len(data) != 1536:
            raise ValueError(f"{filename}: expected 1,536 ramp bytes")
        words = struct.unpack("<768H", data)
        seen = set()
        for target in ramp["patchTargets"]:
            name, expected = target["name"], target["outputRGB16"]
            if name not in patches or name in seen or not rgb(expected, 65535):
                raise ValueError(f"{filename}: invalid output RGB patch {name}")
            actual = [words[channel * 256 + index] for channel, index in enumerate(patches[name])]
            if actual != expected:
                raise ValueError(f"{filename}: RGB patch {name} does not match the manifest")
            seen.add(name)
        if seen != patches.keys():
            raise ValueError(f"{filename}: missing RGB patch targets")
        files[f"fixtures/{filename}"] = data
    return files


def write_kit(path, files):
    sums = "".join(f"{hashlib.sha256(data).hexdigest()}  {name}\n" for name, data in sorted(files.items()))
    with zipfile.ZipFile(path, "w") as archive:
        for name, data in sorted({**files, "SHA256SUMS.txt": sums.encode("ascii")}.items()):
            entry = zipfile.ZipInfo(name)
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            archive.writestr(entry, data)


def package(build_root, output, windows=WINDOWS, *, matrix=False, gpu=False):
    if matrix and gpu:
        raise ValueError("Choose one add-on per invocation")
    if matrix:
        common = {"MATRIX.md": (windows / "MatrixLab" / "README.md").read_bytes()}
        projects = (("", "redlight-matrix-lab.exe"),)
        prefix = "redlight-stage0a-matrix"
    elif gpu:
        common = read_fixtures(windows / "Fixtures" / "generated")
        common["GPU.md"] = (windows / "Redlight.Gpu" / "README.md").read_bytes()
        common["Filter.hlsl"] = (windows / "Redlight.Gpu" / "Filter.hlsl").read_bytes()
        projects = (("", "redlight-gpu-tests.exe"), ("", "redlight-capture-probe.exe"))
        prefix = "redlight-stage0a-gpu"
    else:
        common = read_fixtures(windows / "Fixtures" / "generated")
        common["HARDWARE.md"] = (windows / "HARDWARE.md").read_bytes()
        projects = PROBES.items()
        prefix = "redlight-stage0a"

    kits = {}
    for arch, (build_suffix, machine) in ARCHITECTURES.items():
        files = dict(common)
        files["architecture.txt"] = f"{arch}\n".encode("ascii")
        for project, executable in projects:
            directory = f"{project}-{build_suffix}" if project else build_suffix
            files[executable] = read_pe(build_root / directory / executable, machine)
        kits[f"{prefix}-{arch}.zip"] = files

    output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output) as temporary:
        staged = Path(temporary)
        for name, files in kits.items():
            write_kit(staged / name, files)
        for name in kits:
            (staged / name).replace(output / name)
    return [output / name for name in kits]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--build-root", required=True, type=Path,
                        help="Parent of project build directories, or of aarch64 and x86_64 for add-ons")
    parser.add_argument("--output", required=True, type=Path, help="Directory for both ZIPs")
    add_on = parser.add_mutually_exclusive_group()
    add_on.add_argument("--matrix", action="store_true", help="Build the separate MatrixLab add-ons")
    add_on.add_argument("--gpu", action="store_true", help="Build the separate Direct3D diagnostic add-ons")
    args = parser.parse_args()
    try:
        for path in package(args.build_root, args.output, matrix=args.matrix, gpu=args.gpu):
            print(path.resolve())
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        parser.exit(1, f"Packaging failed: {error}\n")


if __name__ == "__main__":
    main()

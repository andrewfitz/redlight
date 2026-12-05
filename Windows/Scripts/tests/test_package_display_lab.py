"""Verify Stage 0A archive content, fixture validation and architecture guards."""

import hashlib
from importlib.util import module_from_spec, spec_from_file_location
from pathlib import Path
import shutil
import struct
import tempfile
import unittest
import zipfile


SPEC = spec_from_file_location("package_display_lab", Path(__file__).parents[1] / "package-display-lab.py")
PACKAGER = module_from_spec(SPEC)
SPEC.loader.exec_module(PACKAGER)


def pe(machine):
    content = bytearray(64 + 24 + 112 + 40)
    content[:2] = b"MZ"
    struct.pack_into("<I4sHHIIIHHH", content, 60, 64, b"PE\0\0", machine, 1, 0, 0, 0, 112, 2, 0x20B)
    return content


class PackageDisplayLabTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.output = self.root / "artifacts"
        for suffix, machine in PACKAGER.ARCHITECTURES.values():
            for project, executable in PACKAGER.PROBES.items():
                directory = self.root / f"{project}-{suffix}"
                directory.mkdir()
                (directory / executable).write_bytes(pe(machine))

    def test_deterministic_archives_include_only_matching_probes_and_fixtures(self):
        paths = PACKAGER.package(self.root, self.output)
        first_build = [path.read_bytes() for path in paths]
        PACKAGER.package(self.root, self.output)
        self.assertEqual(first_build, [path.read_bytes() for path in paths])
        for path, (arch, (_, machine)) in zip(paths, PACKAGER.ARCHITECTURES.items()):
            with zipfile.ZipFile(path) as archive:
                self.assertEqual(archive.read("architecture.txt"), f"{arch}\n".encode())
                expected_names = {
                    "architecture.txt", "HARDWARE.md", "fixtures/manifest.json", "SHA256SUMS.txt",
                    *PACKAGER.PROBES.values(), *(f"fixtures/{name}" for name in PACKAGER.RAMP_FILES),
                }
                self.assertEqual(archive.namelist(), sorted(expected_names))
                for executable in PACKAGER.PROBES.values():
                    self.assertEqual(archive.read(executable), pe(machine))
                sums = [line.split("  ", 1) for line in archive.read("SHA256SUMS.txt").decode().splitlines()]
                self.assertEqual({name for _, name in sums}, expected_names - {"SHA256SUMS.txt"})
                for checksum, name in sums:
                    self.assertEqual(hashlib.sha256(archive.read(name)).hexdigest(), checksum)

    def test_mixed_machine_fails_before_publishing_either_archive(self):
        binary = self.root / "OverlayLab-x86_64" / "redlight-overlay-lab.exe"
        binary.write_bytes(pe(0xAA64))
        with self.assertRaisesRegex(ValueError, "PE machine 0xaa64, expected 0x8664"):
            PACKAGER.package(self.root, self.output)
        self.assertFalse(self.output.exists())

    def test_fixture_patch_mutation_fails_before_publishing_either_archive(self):
        windows = self.root / "source"
        fixtures = windows / "Fixtures" / "generated"
        shutil.copytree(PACKAGER.WINDOWS / "Fixtures" / "generated", fixtures)
        path = fixtures / "identity.ramp"
        original = path.read_bytes()
        path.write_bytes(bytes([original[0] ^ 1]) + original[1:])
        with self.assertRaisesRegex(ValueError, r"identity\.ramp: RGB patch black"):
            PACKAGER.package(self.root, self.output, windows)
        self.assertFalse(self.output.exists())

    def test_matrix_mode_packages_only_the_matrix_probe_and_runbook(self):
        windows = self.root / "source"
        source = windows / "MatrixLab"
        source.mkdir(parents=True)
        (source / "README.md").write_bytes(b"# Desktop-wide MatrixLab\n")
        executable = "redlight-matrix-lab.exe"
        for suffix, machine in PACKAGER.ARCHITECTURES.values():
            build = self.root / suffix
            build.mkdir()
            (build / executable).write_bytes(pe(machine))

        paths = PACKAGER.package(self.root, self.output, windows, matrix=True)
        for path, (arch, (_, machine)) in zip(paths, PACKAGER.ARCHITECTURES.items()):
            self.assertEqual(path.name, f"redlight-stage0a-matrix-{arch}.zip")
            with zipfile.ZipFile(path) as archive:
                self.assertEqual(set(archive.namelist()),
                                 {"architecture.txt", "MATRIX.md", "SHA256SUMS.txt", executable})
                self.assertEqual(archive.read(executable), pe(machine))
                self.assertEqual(archive.read("MATRIX.md"), b"# Desktop-wide MatrixLab\n")

"""Package the physical Windows test with an already-published Redlight ZIP."""

import argparse
import hashlib
from pathlib import Path
import re
import tempfile
import zipfile

from hdr_reference import reference_png


def sha256(path):
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for chunk in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--product-zip", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True, help="External artifacts directory")
    args = parser.parse_args()
    product = args.product_zip
    if not re.fullmatch(r"Redlight-[a-zA-Z0-9.+-]+-win-(?:arm64|x64)\.zip", product.name):
        parser.error("--product-zip must name a published Redlight ARM64 or x64 product ZIP")

    sidecar = product.with_name(f"{product.name}.sha256")
    if sidecar.read_text(encoding="utf-8-sig").strip().split(maxsplit=1) != [sha256(product), product.name]:
        parser.error(f"SHA256 verification failed for {product}")
    with zipfile.ZipFile(product) as archive:
        members = set(archive.namelist())
        for filename in ("RedlightShell.exe", "Redlight.Host.exe", "redlight.exe"):
            if f"{product.stem}/{filename}" not in members:
                parser.error(f"{product.name} is missing {filename}")

    physical = Path(__file__).resolve().parent
    scripts = physical.parent
    files = (
        (physical / "Run-Redlight-Physical-Check.cmd", "Run-Redlight-Physical-Check.cmd"),
        (physical / "Start-RedlightPhysical.ps1", "Start-RedlightPhysical.ps1"),
        (physical / "PhysicalChoices.ps1", "PhysicalChoices.ps1"),
        (physical / "ShellSurfaceObservation.ps1", "ShellSurfaceObservation.ps1"),
        (physical / "Test-RedlightPhysical.ps1", "Test-RedlightPhysical.ps1"),
        (physical / "InstalledObservation.ps1", "InstalledObservation.ps1"),
        (physical / "Test-RedlightHdr.ps1", "Test-RedlightHdr.ps1"),
        (physical / "HdrProfileProbe.cs", "HdrProfileProbe.cs"),
        (scripts / "test-product.ps1", "test-product.ps1"),
        (scripts / "test-install.ps1", "test-install.ps1"),
        (scripts / "ProductSwatch.cs", "ProductSwatch.cs"),
        (scripts / "GpuEngineCounters.ps1", "GpuEngineCounters.ps1"),
        (scripts.parent / "PHYSICAL-PRODUCT.md", "README.md"),
        (product, product.name),
        (sidecar, sidecar.name),
    )
    output = args.output
    output.mkdir(parents=True, exist_ok=True)
    kit = output / f"{product.stem}-physical-check.zip"
    with tempfile.TemporaryDirectory(dir=output) as staging:
        pending = Path(staging) / kit.name
        pending_checksum = pending.with_name(f"{kit.name}.sha256")
        with zipfile.ZipFile(pending, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            for path, name in files:
                compression = zipfile.ZIP_STORED if path == product else zipfile.ZIP_DEFLATED
                archive.write(path, name, compress_type=compression)
            archive.writestr("HDR-Reference.png", reference_png())
        pending_checksum.write_text(f"{sha256(pending)}  {kit.name}\n", encoding="ascii")
        pending.replace(kit)
        pending_checksum.replace(output / pending_checksum.name)
    print(kit.resolve())


if __name__ == "__main__":
    main()

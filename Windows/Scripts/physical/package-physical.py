"""Package the physical AMD64 test with an already-published Redlight ZIP."""

import argparse
import hashlib
from pathlib import Path
import re
import tempfile
import zipfile


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--product-zip", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True, help="External artifacts directory")
    args = parser.parse_args()
    product = args.product_zip
    if not re.fullmatch(r"Redlight-[a-zA-Z0-9.+-]+-win-x64\.zip", product.name):
        parser.error("--product-zip must name a published Redlight x64 product ZIP")

    sidecar = product.with_name(f"{product.name}.sha256")
    with product.open("rb") as source:
        actual = hashlib.file_digest(source, "sha256").hexdigest()
    if sidecar.read_text(encoding="utf-8-sig").strip().split(maxsplit=1) != [actual, product.name]:
        parser.error(f"SHA256 verification failed for {product}")
    with zipfile.ZipFile(product) as archive:
        members = set(archive.namelist())
        for filename in ("RedlightShell.exe", "Redlight.Host.exe", "redlight.exe"):
            if f"{product.stem}/{filename}" not in members:
                parser.error(f"{product.name} is missing {filename}")

    physical = Path(__file__).resolve().parent
    scripts = physical.parent
    files = (
        (physical / "Test-RedlightPhysical.ps1", "Test-RedlightPhysical.ps1"),
        (scripts / "test-product.ps1", "test-product.ps1"),
        (scripts / "ProductSwatch.cs", "ProductSwatch.cs"),
        (scripts.parent / "PHYSICAL-PRODUCT.md", "README.md"),
        (product, product.name),
        (sidecar, sidecar.name),
    )
    output = args.output
    output.mkdir(parents=True, exist_ok=True)
    kit = output / f"{product.stem}-physical-check.zip"
    with tempfile.TemporaryDirectory(dir=output) as staging:
        pending = Path(staging) / kit.name
        with zipfile.ZipFile(pending, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            for path, name in files:
                compression = zipfile.ZIP_STORED if path == product else zipfile.ZIP_DEFLATED
                archive.write(path, name, compress_type=compression)
        pending.replace(kit)
    print(kit.resolve())


if __name__ == "__main__":
    main()

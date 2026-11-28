"""Compare a one-display Windows Night menu capture with the corresponding Mac snapshot."""
import argparse
from pathlib import Path
import subprocess


WIDTH = 300
# Centers of the Mac layout's flat surfaces in logical points. Avoid glyphs,
# monitor names, anti-aliased edges and the taskbar that surrounds the arrow.
SAMPLES = {
    "panel": (8, 40), "display row": (20, 70), "mode selector": (20, 111),
    "Day": (35, 153), "Warm": (88, 153), "Sunset": (142, 153),
    "Night": (186, 153), "Late": (255, 153), "color fill": (40, 234),
    "color track": (210, 234), "white point fill": (40, 290),
    "white point track": (210, 290), "saturation handle": (20, 346),
    "saturation track": (205, 346), "per-app row": (20, 430), "settings row": (20, 476),
}
ROWS = ("display row", "mode selector", "Day", "color track", "white point track", "per-app row", "settings row")


def read_surface(path):
    # Resize each independently so Retina and Windows DPI use the same units.
    return subprocess.check_output([
        "magick", str(path), "-resize", f"{WIDTH}x", "-alpha", "off", "-depth", "8", "rgb:-",
    ])


def pixel(surface, x, y):
    index = (y * WIDTH + x) * 3
    return tuple(surface[index:index + 3])


def distance(first, second):
    return max(abs(a - b) for a, b in zip(first, second, strict=True))


def row_span(surface, x, y):
    # Small color differences within a WinUI control can result from compositing.
    color = pixel(surface, x, y)
    low = high = y
    while low and distance(pixel(surface, x, low - 1), color) <= 8:
        low -= 1
    while high + 1 < len(surface) // (3 * WIDTH) and distance(pixel(surface, x, high + 1), color) <= 8:
        high += 1
    return low, high


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mac", type=Path, help="one-display-light.png or one-display-dark.png")
    parser.add_argument("windows", type=Path, help="cropped bottom-taskbar popup, Manual Night with factory defaults")
    args = parser.parse_args()
    mac, windows = map(read_surface, (args.mac, args.windows))
    mac_height, windows_height = (len(surface) // (WIDTH * 3) for surface in (mac, windows))
    failures = []
    if mac_height != 508:
        parser.error(f"The one-display Mac reference must measure 300 × 508 points, got 300 × {mac_height}")
    if windows_height < 495:
        parser.error(f"Windows capture is only {windows_height} points tall")
    # Windows captures include the eight-point notification-arrow below the panel.
    if abs(windows_height - mac_height - 8) > 2:
        failures.append(f"popup height {windows_height}, expected {mac_height + 8} including arrow")
    for name, (x, y) in SAMPLES.items():
        actual, reference = pixel(windows, x, y), pixel(mac, x, y)
        if distance(actual, reference) > 8:
            failures.append(f"{name} color {actual}, Mac {reference}")
        if name in ROWS:
            actual_span, reference_span = row_span(windows, x, y), row_span(mac, x, y)
            if distance(actual_span, reference_span) > 3:
                failures.append(f"{name} vertical extent {actual_span}, Mac {reference_span}")
    if failures:
        raise SystemExit("\n".join(failures))
    print(f"Matched {len(SAMPLES)} colors, {len(ROWS)} row positions, and menu height.")


if __name__ == "__main__":
    main()

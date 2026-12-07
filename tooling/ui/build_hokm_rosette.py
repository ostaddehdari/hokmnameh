"""Generate Hokmnameh's original eight-point tilework-inspired ornament."""
import argparse
import math
from pathlib import Path

from PIL import Image, ImageDraw


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    target = parser.parse_args().output
    size = 256
    center = size / 2
    mask = Image.new("L", (size, size))
    brush = ImageDraw.Draw(mask)

    def vertices(n, radius, angle):
        return [
            (center + radius * math.cos(angle + i * math.tau / n),
             center + radius * math.sin(angle + i * math.tau / n))
            for i in range(n)
        ]

    # The outline is a square interleaved with a rotated square. This is
    # decoration only, not a seal, logo, or a marker for a particular card.
    boundary = [
        ((center + r * math.cos(k * math.pi / 8)),
         (center + r * math.sin(k * math.pi / 8)))
        for k in range(16)
        for r in [107 if k % 2 == 0 else 81]
    ]
    brush.line(boundary + boundary[:1], fill=255, width=8, joint="curve")
    inner = vertices(8, 61, math.pi / 8)
    brush.line(inner + inner[:1], fill=220, width=6, joint="curve")
    brush.polygon(vertices(4, 33, 0), fill=255)

    result = Image.new("RGBA", (64, 64), (255, 255, 255, 0))
    result.putalpha(mask.resize(result.size, Image.Resampling.LANCZOS))
    target.parent.mkdir(parents=True, exist_ok=True)
    result.save(target, optimize=True)


if __name__ == "__main__":
    main()

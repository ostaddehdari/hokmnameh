"""Rebuild the five Persian lobby metric labels with a pinned locally installed OFL font."""
import argparse
import hashlib
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont, features

FONT_SHA256 = "ded6fc7359ca36d15d7aab9ef0c066e21ce48b26a069994d6602fa2cb9a1b952"
LABELS = [("Cup", "جام"), ("League", "لیگ"), ("Coins", "سکه"), ("Diamonds", "الماس"), ("Missions", "مأموریت")]
def build(font_path, output):
    if not features.check("raqm") or hashlib.sha256(font_path.read_bytes()).hexdigest() != FONT_SHA256:
        raise SystemExit("Require Pillow/libraqm and the pinned Noto Sans Arabic Bold file")
    font = ImageFont.truetype(str(font_path), 32, layout_engine=ImageFont.Layout.RAQM)
    size = (1024, 96)
    image = Image.new("RGBA", size)
    draw = ImageDraw.Draw(image)
    rects = []
    cell_width = 192
    for i, (key, label) in enumerate(LABELS):
        box = draw.textbbox((0, 0), label, font=font, direction="rtl", language="fa")
        width, height = box[2] - box[0], box[3] - box[1]
        if width > cell_width - 8 or height > size[1] - 8:
            raise ValueError(f"Label exceeds atlas cell: {key}")
        x = 8 + i * cell_width + (cell_width - width) // 2
        y = (size[1] - height) // 2
        draw.text((x - box[0], y - box[1]), label, font=font, fill=(255,255,255,255),
                  direction="rtl", language="fa")
        rects.append(f"{key}|{x}|{size[1]-y-height}|{width}|{height}")
    output.mkdir(parents=True, exist_ok=True)
    image.save(output / "LobbyMetricFa.png", optimize=True)
    (output / "LobbyMetricFaRects.txt").write_text("\n".join(rects) + "\n", encoding="utf-8")

if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("font", type=Path)
    parser.add_argument("output", type=Path)
    arg = parser.parse_args()
    build(arg.font, arg.output)

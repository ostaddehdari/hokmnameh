#!/usr/bin/env python3
"""Build the small, offline-rendered Persian match status atlas (Pillow + libraqm).
Uses Noto Sans Arabic Regular, SIL OFL 1.1 (Google Inc./Google LLC), via --font.
Only the rasterized text is shipped; no font file or runtime shaping dependency.
"""
import argparse
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont, features

LABELS = {
    "round": "راند", "score": "امتیاز", "team": "تیم",
    "wins": "برنده شد", "final-score": "نتیجه نهایی",
    "hokm": "حکم", "not-chosen": "انتخاب نشده",
    "Spades": "پیک", "Hearts": "دل", "Diamonds": "خشت", "Clubs": "گشنیز",
    "tricks": "دست‌های برده", "you": "شما", "partner": "یار شما",
    "seat": "صندلی", "hakem": "حاکم", "cards": "کارت",
    "won-last": "دست آخر را برد", "completed-tricks": "دست‌های کامل‌شده",
    "no-tricks": "هنوز دستی کامل نشده است", "trick": "دست",
    "not-observed": "ثبت نشده", "won": "برنده شد",
    "colon": ":", "divider": "،",
}
DIGITS = str.maketrans("0123456789", "۰۱۲۳۴۵۶۷۸۹")
LABELS.update({f"n{i}": str(i).translate(DIGITS) for i in range(32)})

def build(font_path: Path, output: Path) -> None:
    if not features.check("raqm"):
        raise SystemExit("Pillow libraqm is required for Persian shaping")
    font = ImageFont.truetype(str(font_path), 40, layout_engine=ImageFont.Layout.RAQM)
    width, max_height, pad = 1024, 1024, 6
    atlas = Image.new("RGBA", (width, max_height))
    draw = ImageDraw.Draw(atlas)
    x = y = pad
    row_height = 0
    entries = []
    for key, label in LABELS.items():
        measure = draw.textbbox((0, 0), label, font=font, direction="rtl", language="fa")
        w, h = measure[2] - measure[0] + 4, measure[3] - measure[1] + 4
        if x + w + pad > width:
            x, y, row_height = pad, y + row_height + pad, 0
        if y + h + pad > max_height:
            raise SystemExit("Atlas exceeds fixed 1024px budget")
        draw.text((x + 2 - measure[0], y + 2 - measure[1]), label, font=font,
                  direction="rtl", language="fa", fill=(255, 255, 255, 255))
        entries.append((key, x, y, w, h))
        row_height = max(row_height, h)
        x += w + pad
    used = y + row_height + pad
    height = 1 << (used - 1).bit_length()
    atlas = atlas.crop((0, 0, width, height))
    output.mkdir(parents=True, exist_ok=True)
    atlas.save(output / "MatchStatusFa.png", optimize=True)
    # Unity texture UV origin is bottom-left, unlike Pillow.
    (output / "MatchStatusFaRects.txt").write_text(
        "".join(f"{key}|{x}|{height-y-h}|{w}|{h}\n" for key, x, y, w, h in entries),
        encoding="utf-8",
    )

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--font", type=Path, required=True)
    parser.add_argument("--output", type=Path, default=Path(
        "unity/Assets/Hokmnameh/Resources/Hokmnameh"))
    args = parser.parse_args()
    build(args.font, args.output)

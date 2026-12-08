#!/usr/bin/env python3
"""Generate the Persian practice review coverage and captured-only controls."""
import argparse
import runpy
from pathlib import Path

LABELS = {
    "captured": "ثبت‌شده",
    "of": "از",
    "reported": "دست گزارش‌شده",
    "unknown-final": "شمار نهایی دست‌های این دور مشاهده نشده است.",
    "earlier": "دست ثبت‌شده قبلی",
    "later": "دست ثبت‌شده بعدی",
}
DIGITS = str.maketrans("0123456789", "۰۱۲۳۴۵۶۷۸۹")
LABELS.update({f"n{i}": str(i).translate(DIGITS) for i in range(14)})

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--font", type=Path, required=True)
    parser.add_argument("--output", type=Path, default=Path(
        "unity/Assets/Hokmnameh/Resources/Hokmnameh"))
    args = parser.parse_args()
    build = runpy.run_path(str(Path(__file__).with_name("generate-match-status-atlas.py")))["build"]
    build(args.font, args.output, LABELS, "PracticeReviewCoverageFa", font_size=32, dense=True)

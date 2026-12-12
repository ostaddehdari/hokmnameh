"""Generate shaped Persian UI labels with Vazirmatn v33.003 Bold and Pillow/libraqm."""
import argparse
import hashlib
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont, features

LABELS = {
    "HOKMNAMEH": "حکمنامه",
    "CHOOSE A TABLE": "زمین بازی را انتخاب کنید",
    "Academy": "آکادمی",
    "PRACTICE WITH BOTS": "تمرین با ربات‌ها",
    "Free Play": "بازی آزاد",
    "CASUAL ONLINE": "مسابقهٔ دوستانهٔ آنلاین",
    "Ranked": "رتبه‌بندی",
    "NOT OPEN YET": "هنوز فعال نیست",
    "Sponsored": "تورنمنت اسپانسری",
    "Local play & options": "بازی محلی و تنظیمات",
    "No coin entry fee": "ورود بدون هزینهٔ سکه",
    "ACADEMY": "آکادمی",
    "PLAY AT YOUR PACE": "با سرعت خودتان تمرین کنید",
    "Beginner": "مبتدی",
    "OFFLINE": "آفلاین",
    "Intermediate": "متوسط",
    "Hard": "سخت",
    "Online practice": "تمرین آنلاین",
    "ACADEMY PROGRESS": "پیشرفت آکادمی",
    "Back to tables": "بازگشت به زمین‌ها",
    "Dashboard": "داشبورد",
    "Online profile": "پروفایل آنلاین",
    "VIEW ACCOUNT ONLINE": "مشاهدهٔ حساب آنلاین",
    "Close": "بستن",
    "Royal Legacy": "میراث پادشاهان",
    "STORY PREVIEW": "پیش‌نمایش داستان",
    "The Broken Crown": "تاج شکسته",
    "A crown scattered in pieces": "تاجی که تکه‌هایش پراکنده‌اند",
    "Hall of Forgotten Kings": "تالار پادشاهان فراموش‌شده",
    "Portraits hide another clue": "سرنخی دیگر میان پرتره‌هاست",
    "Progress and rewards are not live": "پیشرفت و پاداش هنوز فعال نیست",
    "Back to dashboard": "بازگشت به داشبورد",
    "Rules of Hokm": "راهنمای بازی حکم",
    "Back to Academy": "بازگشت به آکادمی",
    "Choose hokm": "انتخاب حکم",
    "The Hakem chooses after five cards": "حاکم بعد از پنج کارت حکم را انتخاب می‌کند",
    "Then each player gets four and four": "بعد به هر نفر دو دستهٔ چهارتایی می‌رسد",
    "Follow the led suit": "از خال شروع پیروی کنید",
    "If you have none, play any card": "اگر از آن خال ندارید، هر کارتی آزاد است",
    "Highest trump wins; otherwise highest led suit": "بالاترین حکم؛ بی‌حکم، بالاترینِ خال شروع",
    "Score and win": "امتیاز و برد",
    "Seven tricks win the hand": "با هفت دورِ برده، دست را می‌برید",
    "A regular hand is worth one point": "برد معمولی یک امتیاز دارد",
    "Sweep: Hakem’s team 2; opponents 3": "هفت‌صفر: حاکم ۲، حریفِ حاکم ۳",
    "Reach seven points to win": "برد بازی با حداقل هفت امتیاز",
}

MATCH_LABELS = {
    "Spades": "پیک",
    "Hearts": "دل",
    "Diamonds": "خشت",
    "Clubs": "گشنیز",
    "Choose a legal card, then confirm": "یک کارت مجاز انتخاب و تأیید کنید",
    "Choose hokm": "خال حکم را انتخاب کنید",
    "Choosing hokm": "حاکم در حال انتخاب حکم است",
    "Waiting for the deal": "منتظر توزیع کارت‌ها",
    "Waiting for the next turn": "منتظر نوبت بعدی",
    "Play selected card": "تأیید و بازی کارت",
    "Last trick": "دور قبلی",
    "Show practice trick history": "نمایش تاریخچهٔ تمرین",
    "Hide practice trick history": "بستن تاریخچهٔ تمرین",
    "Previous trick": "دست قبلی",
    "Next trick": "دست بعدی",
    "Play again": "بازی دوباره",
    "Back to Academy": "بازگشت به آکادمی",
    "Offline practice does not award online XP, coins, or rank.": "بدون پاداش و رتبهٔ آنلاین",
}


# Small fixed labels in two compact rows below the existing three-column match labels.
MATCH_MOTION_LABELS = {
    "Deal motion": "حرکت کارت‌ها",
    "Reduced": "کم‌تحرک",
    "Fast": "سریع",
    "Normal": "عادی",
    "Cinematic": "سینمایی",
    "Skip": "رد کردن حرکت",
    "Initial deal · 5": "توزیع ۵ کارت",
    "Second deal · 4": "۴ کارت دوم",
    "Final deal · 4": "۴ کارت آخر",
    "Cut confirmed": "برش تأیید شد",
    "Motion settings": "تنظیم حرکت",
    "Hide motion settings": "بستن تنظیم حرکت",
}


ACADEMY_HISTORY_LABELS = {
    "xp-ineligible": "مشمول تجربه نبود",
    "xp-not-recorded": "تجربه‌ای ثبت نشد",
    "observed-only": "فقط دست‌های دیده‌شده روی این دستگاه",
    "rematch": "تمرین آنلاین دوباره",
    "rematch-pending": "در حال باز کردن میز تمرین تازه…",
    "rematch-failed": "میز تازه باز نشد؛ نتیجه محفوظ است.",
    "open-xp": "نمایش امتیاز تجربهٔ ثبت‌شده",
    "hide-xp": "بستن امتیاز تجربه",
    "scope": "دورهای اخیر تمرین آنلاین این حساب",
    "not-match": "این فهرست فقط مربوط به بازی فعلی نیست.",
    "open-history": "دورهای اخیر تمرین",
    "hide-history": "بستن سابقهٔ تمرین",
    "loading": "در حال دریافت سابقهٔ تمرین…",
    "unavailable": "سابقهٔ تمرین در دسترس نیست.",
    "retry": "تلاش دوباره",
    "empty": "در ۳۰ روز گذشته تمرین آنلاینی ثبت نشده.",
    "won": "برد",
    "lost": "باخت",
    "xp": "تجربه",
}
PERSIAN_DIGITS = "۰۱۲۳۴۵۶۷۸۹"
CUT_LABELS = {
    "wait-cutter": "منتظر برش توسط بازیکن مجاز",
    "wait-state": "منتظر وضعیت تازهٔ میز",
    "cut-help": "دسته را بکشید یا از نوار استفاده کنید.",
    "cut-confirm": "تأیید برش در موقعیت",
}

ONLINE_CONNECTION_LABELS = {
    "sync": "همگام‌سازی صندلی؛ حرکت متوقف است",
    "live": "ارتباط زنده برقرار است",
    "fallback": "میز به‌روز است؛ بازیابی ارتباط زنده",
    "reconnecting": "اتصال دوباره؛ حرکت متوقف است",
    "no-room": "به میزی وصل نیستید",
    "cut-clock": "زمان تقریبی برش:",
    "turn-clock": "زمان تقریبی نوبت:",
    "seconds": "ثانیه",
}


PROFILE_HUD_LABELS = {
    "guest": "مهمان",
    "level": "سطح",
    "reputation": "اعتبار",
}


BEHAVIOR_REVIEW_LABELS = {
    "show": "نمایش سابقهٔ بازی",
    "hide": "بستن سابقهٔ بازی",
    "loading": "در انتظار پاسخ سرور…",
    "unavailable": "سابقهٔ تازه دریافت نشد.",
    "retry": "تلاش دوباره",
    "send-failed": "دریافت اعتراض تأیید نشد.",
    "none": "وضعیت: بدون بررسی",
    "notice": "وضعیت: تذکر",
    "review": "وضعیت: نیازمند بررسی",
    "priority-review": "وضعیت: بررسی با اولویت",
    "leave-count": "تعداد بازی‌ها با ترک صریح:",
    "network": "حرکت خودکار سطح بررسی را بالا نمی‌برد.",
    "empty": "در ۳۰ روز گذشته رخدادی ثبت نشده.",
    "automatic": "حرکت خودکار؛ نیاز به اعتراض نیست.",
    "left": "ترک صریح بازی",
    "received": "اعتراض ثبت شد؛ نتیجه نمایش داده نمی‌شود.",
    "connection": "مشکل اتصال",
    "accidental": "اشتباهی",
    "other": "سایر",
    "confirm": "ارسال اعتراض",
    "cancel": "انصراف",
}


LOCAL_MENU_LABELS = {
    "local-title": "بازی روی شبکهٔ محلی",
    "join-title": "پیوستن به میز نزدیک",
    "more": "گزینه‌های بیشتر",
    "less": "بستن گزینه‌های بیشتر",
    "show-seat-code": "نمایش کد خصوصی",
    "hide-seat-code": "پنهان کردن کد خصوصی",
}


PRACTICE_REVIEW_LABELS = {
    "trump-win": "بالاترین کارتِ حکم برنده شد.",
    "led-win": "بالاترین کارتِ خال شروع برنده شد.",
}


FREE_ROOM_LABELS = {
    "free-title": "بازی آزاد؛ منتظر بازیکنان",
    "players": "بازیکنان:",
    "of": "از",
    "code-title": "کد میز را به دوستانتان بدهید.",
    "copy": "کپی کد میز",
    "copied": "کد میز کپی شد",
    "create": "ساخت میز آزاد",
    "create-cut": "ساخت میز آزاد با برش",
    "join-title": "کد میز دوستتان را وارد کنید.",
    "join": "پیوستن با کد میز",
}


CARD_BACK_LABELS = {
    "heading": "پشت کارت‌ها؛ فقط روی این دستگاه",
    "classic": "کلاسیک",
    "lapis": "لاجوردی",
    "selected": "انتخاب شده",
}


BOT_STATUS_LABELS = {
    "online": "تمرین آنلاین:",
    "offline": "تمرین آفلاین:",
    "beginner": "مبتدی",
    "intermediate": "متوسط",
    "hard": "سخت",
    "seat": "صندلی میز",
    "lan-replacement": "ربات جانشین؛ سطح",
    "pending": "در حال بررسی کنترل صندلی شما…",
    "bot-active": "ربات جانشین به‌جای شما بازی می‌کند.",
    "return": "بازگشت به صندلی من",
    "confirm-help": "ربات بازی می‌کند؛ بازگشت ممکن است.",
    "confirm-leave": "تأیید جانشینی ربات",
    "cancel": "انصراف",
    "offer": "ربات به‌جای من بازی کند",
    "n2": "۲",
    "n3": "۳",
    "n4": "۴",
}


REACTION_PREVIEW_LABELS = {
    "open": "پیش‌نمایش واکنش‌های میز",
    "close": "بستن پیش‌نمایش واکنش‌ها",
    "read-only": "فقط پیش‌نمایش؛ ارسال غیرفعال است.",
    "loading": "در حال دریافت واکنش‌های آماده…",
    "unavailable": "واکنش‌ها در دسترس نیستند.",
    "retry": "تلاش دوباره",
    "phrases": "پیام‌های آماده",
    "gg": "بازی خوبی بود",
    "thanks": "ممنون",
    "congrats": "تبریک",
    "stickers": "استیکرها",
    "applause": "دست زدن",
    "handshake": "دست دادن",
}

RESULT_REACTION_LABELS = {
    "open": "واکنش‌های میز",
    "close": "بستن واکنش‌ها",
    "choose": "یک واکنش انتخاب کنید.",
    "saved": "واکنش شما ثبت شد.",
    "waiting": "واکنش‌ها هم‌زمان نمایش داده می‌شوند.",
    "empty": "واکنشی برای نمایش نیست.",
    "closed": "زمان واکنش‌ها تمام شد.",
    "seat0": "صندلی ۱",
    "seat1": "صندلی ۲",
    "seat2": "صندلی ۳",
    "seat3": "صندلی ۴",
    "manage": "گزینه‌ها",
    "mute": "بی‌صدا کردن",
    "unmute": "رفع بی‌صدا",
    "muted": "بی‌صدا",
    "report": "گزارش واکنش",
    "reported": "گزارش ثبت شد.",
    "cancel": "لغو گزارش",
    "reason": "برای ارسال گزارش، دلیل را انتخاب کنید.",
    "harassment": "مزاحمت",
    "suspected-signaling": "علامت‌دهی مشکوک",
    "other-policy": "تخلف دیگر",
    **{key: REACTION_PREVIEW_LABELS[key] for key in
       ("gg", "thanks", "congrats", "applause", "handshake", "loading", "unavailable", "retry")},
}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("font", type=Path)
    parser.add_argument("output", type=Path)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--match", action="store_true", help="Generate the match table atlas")
    modes.add_argument("--academy-history", action="store_true", help="Generate the Academy history atlas")
    modes.add_argument("--cut", action="store_true", help="Generate the local/online cut atlas")
    modes.add_argument("--online-connection", action="store_true", help="Generate the online connection and clock atlas")
    modes.add_argument("--profile-hud", action="store_true", help="Generate the profile HUD atlas")
    modes.add_argument("--behavior-review", action="store_true", help="Generate the behavior review atlas")
    modes.add_argument("--local-menu", action="store_true", help="Generate the local play menu atlas")
    modes.add_argument("--practice-review", action="store_true", help="Generate the practice review atlas")
    modes.add_argument("--free-room", action="store_true", help="Generate the free room invitation atlas")
    modes.add_argument("--card-backs", action="store_true", help="Generate the card back picker atlas")
    modes.add_argument("--bot-status", action="store_true", help="Generate the bot status atlas")
    modes.add_argument("--reaction-preview", action="store_true", help="Generate the read-only reaction atlas")
    modes.add_argument("--result-reactions", action="store_true", help="Generate final-table reaction labels")
    args = parser.parse_args()
    digest = hashlib.sha256(args.font.read_bytes()).hexdigest()
    if digest != "f635fdbea28f265de395ba83b4b1570dcf2f58d13c65469e61903b1c2d2ae723":
        raise SystemExit("Expected the pinned upstream Vazirmatn Bold font.")
    if not features.check_feature("raqm"):
        raise SystemExit("Pillow with libraqm is required for Persian shaping.")
    labels, stem = (MATCH_LABELS, "MatchFa") if args.match else (LABELS, "LobbyFa")
    if args.academy_history:
        labels, stem = ACADEMY_HISTORY_LABELS, "AcademyHistoryFa"
    if args.cut:
        labels, stem = CUT_LABELS, "CutFa"
    if args.online_connection:
        labels, stem = ONLINE_CONNECTION_LABELS, "OnlineConnectionFa"
    if args.profile_hud:
        labels, stem = PROFILE_HUD_LABELS, "ProfileHudFa"
    if args.behavior_review:
        labels, stem = BEHAVIOR_REVIEW_LABELS, "BehaviorReviewFa"
    if args.local_menu:
        labels, stem = LOCAL_MENU_LABELS, "LocalMenuFa"
    if args.practice_review:
        labels, stem = PRACTICE_REVIEW_LABELS, "PracticeReviewFa"
    if args.free_room:
        labels, stem = FREE_ROOM_LABELS, "FreeRoomFa"
    if args.card_backs:
        labels, stem = CARD_BACK_LABELS, "CardBackOptionsFa"
    if args.bot_status:
        labels, stem = BOT_STATUS_LABELS, "BotStatusFa"
    if args.reaction_preview:
        labels, stem = REACTION_PREVIEW_LABELS, "ReactionPreviewFa"
    if args.result_reactions:
        labels, stem = RESULT_REACTION_LABELS, "ResultReactionFa"
    width, height = 1024, (128 if args.profile_hud or args.practice_review else 256 if args.card_backs or args.cut or args.online_connection or args.local_menu else 512 if args.match or args.academy_history or args.behavior_review or args.free_room or args.bot_status or args.reaction_preview else 1024)
    atlas = Image.new("RGBA", (width, height), (255, 255, 255, 0))
    draw = ImageDraw.Draw(atlas)
    rows = []
    row_step = 63 if args.academy_history else 68
    cells = [(key, label, i % 3 * 336 + 8, i // 3 * row_step + 8, 320, 55, 52)
             for i, (key, label) in enumerate(labels.items())]
    if args.academy_history or args.cut or args.online_connection or args.profile_hud or args.free_room:
        digits_top = ((len(labels) + 2) // 3) * row_step + 8
        cells.extend((f"d{i}", digit, i * 64 + 8, digits_top, 56, 49, 42)
                     for i, digit in enumerate(PERSIAN_DIGITS))
    if args.behavior_review:
        digits_top = ((len(labels) + 2) // 3) * 68 + 8
        cells.extend((f"d{i}", digit, i * 64 + 8, digits_top, 56, 27, 24)
                     for i, digit in enumerate(PERSIAN_DIGITS))
    if args.match:
        motion_top = ((len(labels) + 2) // 3) * 68 + 8
        cells.extend((key, label, i % 6 * 168 + 8, motion_top + i // 6 * 46, 156, 42, 42)
                     for i, (key, label) in enumerate(MATCH_MOTION_LABELS.items()))
    for key, text, x, y, max_w, max_h, max_size in cells:
        for size in range(max_size, 16, -1):
            font = ImageFont.truetype(str(args.font), size, layout_engine=ImageFont.Layout.RAQM)
            opts = {"font": font, "direction": "rtl", "language": "fa"}
            l, t, r, b = draw.textbbox((0, 0), text, **opts)
            w, h = r - l + 8, b - t + 8
            if w <= max_w and h <= max_h:
                break
        else:
            raise ValueError(f"Label would exceed its atlas cell: {key}")
        if y + h > height:
            raise ValueError(f"Label exceeds atlas height: {key}")
        draw.text((x + 4 - l, y + 4 - t), text, fill=(255, 255, 255, 255), **opts)
        rows.append(f"{key}|{x}|{height - y - h}|{w}|{h}")
    args.output.mkdir(parents=True, exist_ok=True)
    atlas.save(args.output / (stem + ".png"), optimize=True)
    (args.output / (stem + "Rects.txt")).write_text("\n".join(rows) + "\n", encoding="utf-8")

if __name__ == "__main__":
    main()

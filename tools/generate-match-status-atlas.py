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

LAN_LABELS = {
    "close-title": "میز محلی بسته شود؟",
    "everyone-disconnects": "اتصال همه بازیکنان این میز قطع می‌شود.",
    "no-host-transfer": "این میز به میزبان دیگری منتقل نمی‌شود.",
    "keep-playing": "ادامه بازی",
    "close-everyone": "بستن میز برای همه",
    "connection-ended": "اتصال میز محلی پایان یافت",
    "join-failed": "اتصال به میز محلی برقرار نشد",
    "new-table": "برای ادامه، میز محلی تازه‌ای بسازید یا به آن بپیوندید.",
    "check-wifi": "شبکه وای‌فای و نشانی میزبان را بررسی کنید.",
    "ask-code": "کد خصوصی صندلی خود را از میزبان بگیرید.",
    "local-options": "تنظیمات بازی محلی",
    "back-tables": "بازگشت به زمین‌ها",
    "back-menu": "بازگشت به منو",
    "no-rewards": "بازی محلی امتیاز تجربه، سکه یا رتبه آنلاین ندارد.",
    "host-game": "میزبان بازی محلی، چهار نفر",
    "join-game": "پیوستن به میز محلی",
    "host-address": "نشانی محلی دستگاه میزبان",
    "private-seat-code": "کد خصوصی صندلی از میزبان",
    "hotspot-hint": "به وای‌فای میزبان وصل شوید و نشانی محلی را وارد کنید.",
    "invalid-address": "نشانی معتبر محلی میزبان را وارد کنید.",
    "invalid-code": "کد خصوصی ۳۲ کاراکتری صندلی را وارد کنید.",
    "host-start-failed": "میز محلی باز نشد؛ تنظیمات شبکه را بررسی کنید.",
    "join-start-failed": "شروع اتصال ناموفق بود؛ دوباره تلاش کنید.",
}

PRACTICE_KEYBOARD_LABELS = {
    "choose-and-confirm": "کلیدهای چپ و راست: انتخاب کارت، اینتر: تأیید",
}

PRACTICE_TURN_RULE_LABELS = {
    "first-five": "حکم را با همان پنج کارت اول انتخاب کنید.",
    "lead": "شما دست را شروع می‌کنید؛ هر کارتی مجاز است.",
}
for english, persian in (("Spades", "پیک"), ("Hearts", "دل"), ("Diamonds", "خشت"), ("Clubs", "گشنیز")):
    PRACTICE_TURN_RULE_LABELS[f"follow-{english}"] = f"خالِ شروع {persian} است؛ باید از همان خال بازی کنید."
    PRACTICE_TURN_RULE_LABELS[f"void-{english}"] = f"{persian} ندارید؛ هر کارتی، حتی حکم، مجاز است."

TABLE_FELT_LABELS = {
    "heading": "رنگ میز؛ فقط روی این دستگاه",
    "green": "سبز کلاسیک",
    "lapis": "لاجوردی",
    "selected": "انتخاب شده",
}

LAN_JOIN_PROGRESS_LABELS = {
    "reaching-host": "در حال اتصال به دستگاه میزبان…",
    "verifying-seat": "در حال تأیید صندلی خصوصی شما…",
    "cancel-join": "لغو تلاش برای پیوستن",
    "host-unreachable": "اتصال به دستگاه میزبان برقرار نشد.",
    "seat-unconfirmed": "اتصال برقرار شد، اما صندلی تأیید نشد.",
    "ask-invite": "از میزبان دربارهٔ صندلی خالی و دعوت خصوصی آن بپرسید.",
}

ACADEMY_STARTER_LABELS = {
    "eligible-rounds": "دورهای واجد شرایط:",
    "practice-xp": "تجربهٔ تمرین آنلاین:",
    "credit-recorded": "اعتبار آغازین ثبت شد:",
    "claim-pending": "در انتظار تأیید سرور…",
    "claim-unconfirmed": "ثبت اعتبار تأیید نشد؛ وضعیت را تازه‌سازی کنید.",
    "first-practice": "یک دور تمرین آنلاینِ واجد شرایط را تمام کنید.",
    "claim-ready": "اعتبار آغازین یک‌باره را می‌توانید دریافت کنید.",
    "not-wallet": "اعتبار آغازین از کیف پول سکه جداست.",
    "claim": "دریافت اعتبار آغازین",
    "refresh-progress": "تازه‌سازی پیشرفت آکادمی",
}
ACADEMY_STARTER_LABELS.update({f"d{i}": digit for i, digit in enumerate("۰۱۲۳۴۵۶۷۸۹")})

DISCOVERY_LABELS = {
    "addresses": "نشانی‌های محلی میزبان در شبکه وای‌فای مشترک",
    "no-address": "نشانی محلی سازگار پیدا نشد.",
    "copy-address": "برای کپی نشانی روی آن بزنید؛ کد صندلی را جداگانه بدهید.",
    "refresh": "تازه‌سازی نشانی‌های محلی",
    "hotspot-settings": "نشانی را در تنظیمات وای‌فای یا هات‌اسپات بررسی کنید.",
    "router-fallback": "در صورت مشکل هات‌اسپات، هر چهار گوشی به یک مودم وصل شوند.",
}

INVITATION_LABELS = {
    "select-ip": "نشانی شبکه مشترک را برای کپی یا دعوت انتخاب کنید.",
    "selected-ip": "نشانی انتخاب‌شده برای دعوت",
    "private-only": "کد یا دعوت خصوصی هر صندلی را فقط به همان بازیکن بدهید.",
    "choose-first": "برای کپی دعوت کامل ابتدا نشانی میزبان را انتخاب کنید.",
    "paste-invite": "جای‌گذاری دعوت خصوصی",
    "copied": "کپی شد؛ اطلاعات خصوصی را فقط به بازیکن مورد نظر بدهید.",
    "loaded": "دعوت آماده است؛ نشانی را بررسی کنید و سپس بپیوندید.",
    "invalid": "دعوت محلی نامعتبر است؛ می‌توانید دستی وارد کنید.",
    "clipboard": "حافظه کپی در دسترس نیست؛ اطلاعات را دستی وارد کنید.",
    "connecting": "در حال اتصال به میزبان…",
}
for seat, digit in enumerate("۲۳۴", 1):
    INVITATION_LABELS[f"copy-code-{seat}"] = f"کپی کد صندلی {digit}"
    INVITATION_LABELS[f"copy-invite-{seat}"] = f"کپی دعوت صندلی {digit}"
    INVITATION_LABELS[f"your-seat-{seat}"] = f"صندلی شما در میز: {digit}"
    INVITATION_LABELS[f"waiting-{seat}"] = f"صندلی {digit}: منتظر بازیکن"
    INVITATION_LABELS[f"paired-{seat}"] = f"صندلی {digit}: بازیکن متصل است"
for seat, digit in enumerate("۱۲۳۴"):
    INVITATION_LABELS[f"cut-seat-{seat}"] = f"بازیکن صندلی {digit} کارت‌ها را می‌بُرد."
    INVITATION_LABELS[f"players-{seat + 1}"] = f"بازیکنان متصل: {digit} از ۴"

DECISION_COACH_LABELS = {
    "open": "مرور تصمیم‌های من",
    "close": "بستن مرور تصمیم‌ها",
    "requesting": "درخواست گزارش خصوصی…",
    "pending": "در حال بررسی مسابقه پایان‌یافته…",
    "retry-later": "گزارش آماده نیست. چند ثانیه دیگر بررسی کنید.",
    "retry": "بررسی دوباره",
    "unavailable": "گزارش این مسابقه در دسترس نیست.",
    "observed": "تصمیم‌های دستی",
    "inspected": "تصمیم‌های نمونه‌گیری‌شده",
    "evaluated": "تصمیم‌های ارزیابی‌شده",
    "simulation": "برآوردها بر اساس موقعیت‌ها و روش‌های بازی فرضی هستند.",
    "uncertainty": "بازه آماری معیار سنجش مهارت بازیکن نیست.",
    "no-decisions": "تصمیم قابل‌ارزیابی برای مدل وجود نداشت.",
    "prev": "تصمیم قبل",
    "next": "تصمیم بعد",
    "trump-round": "انتخاب حکم، دور",
    "card-round": "انتخاب کارت، دور",
    "match-horizon": "برآورد برد مسابقه",
    "round-horizon": "برآورد برد این دور",
    "chosen-card": "انتخاب شما",
    "best-card": "بالاترین برآورد مدل",
    "tip-forced": "تنها یک کارت مجاز بود و گزینه دیگری وجود نداشت.",
    "tip-lead": "برای شروع دست، خال‌های ممکن را مقایسه کنید.",
    "tip-follow": "خال شروع را دنبال کنید و رتبه‌های مجاز را بسنجید.",
    "tip-void": "اگر خال شروع را ندارید، رد کردن و بریدن را بسنجید.",
    "tip-trump": "خال حکم را با توجه به پنج کارت اول مقایسه کنید.",
    "chosen-estimate": "برآورد انتخاب شما",
    "best-estimate": "برآورد گزینه برتر مدل",
    "chosen-range": "بازه نمونه‌گیری ۹۵٪ انتخاب شما",
    "gap": "اختلاف برآورد، واحد درصد",
    "gap-range": "بازه اختلاف، واحد درصد",
    "overlap": "مدل تفاوت این گزینه‌ها را با اطمینان تشخیص نمی‌دهد.",
    "early-gap": "میانگین اختلاف نمونه‌های ابتدایی",
    "late-gap": "میانگین اختلاف نمونه‌های پایانی",
    "small-sample": "این نمونه کوچک، روند بلندمدت را نشان نمی‌دهد.",
}


ARENA_PRACTICE_LABELS = {
    "open": "تمرین آرنا در یونیتی", "title": "تمرین آرنا",
    "sandbox": "آزمایشی، فقط در ویرایشگر، بدون پاداش آنلاین", "exit": "بازگشت به تنظیمات محلی",
    "hide-guide": "بستن راهنما", "show-guide": "نمایش راهنما",
    "start-hakem": "تمرین در نقش حاکم", "start-veto": "تمرین در برابر حاکم",
    "practice-note": "شما و سه ربات تمرینی در چهار صندلی",
    "guide-veto": "وتو با یک شارژ، رد حکم پیشنهادی حریف",
    "guide-delegate": "تفویض حکم با یک شارژ، انتخاب حکم به دست یار",
    "guide-lead": "واگذاری سرنوبت با یک شارژ، شروع بازی با کارت یار",
    "guide-break": "شکستن خال با دو شارژ، بازی کارت از خال دیگر",
    "guide-confirm": "زمان را ببینید و انتخابتان را تأیید کنید.",
    "effects-on": "جلوه قدرت‌ها روشن", "effects-off": "جلوه قدرت‌ها خاموش",
    "reduced": "حرکت کاهش‌یافته فعال است.", "unavailable": "ساخت راند تمرینی ناموفق بود.",
    "ChooseTrump": "انتخاب حکم", "VetoWindow": "مهلت وتوی حکم",
    "ChooseAfterVeto": "انتخاب حکم تازه پس از وتو", "OpeningWindow": "مهلت واگذاری سرنوبت",
    "Playing": "بازی کارت", "Finished": "راند تمام شد",
    "DelegateTrump": "تفویض حکم با یک شارژ", "VetoTrump": "وتوی حکم با یک شارژ",
    "TransferLead": "واگذاری سرنوبت با یک شارژ", "BreakSuit": "شکستن خال با دو شارژ",
    "PlayCard": "بازی کارت انتخاب‌شده", "Pass": "عبور",
    "charges": "شارژهای شما", "seconds": "ثانیه باقی‌مانده", "current-seat": "صندلی نوبت‌دار",
    "seat": "صندلی", "your-tricks": "دست‌های برده تیم شما", "their-tricks": "دست‌های برده تیم مقابل",
    "trump": "حکم", "trump-proposed": "حکم پیشنهادی", "current-trick": "دست جاری",
    "last-trick": "دست پیشین", "your-hand": "کارت‌های شما", "break-cancel": "لغو شکستن خال",
    "wait": "در انتظار صندلی دیگر", "confirm": "تأیید انتخاب", "clear": "پاک کردن انتخاب",
    "won": "تیم شما برنده شد.", "lost": "تیم مقابل برنده شد.", "again": "انتخاب تمرین دیگر",
    "rejected": "فرمان در دسترس نیست. در نوبت جاری دوباره انتخاب کنید.",
    "Spades": "پیک", "Hearts": "دل", "Diamonds": "خشت", "Clubs": "گشنیز",
}


RANKED_REHEARSAL_LABELS = {
    "solo": "تمرین ورود انفرادی", "duo": "تمرین ورود دونفره", "local": "تمرین آفلاین در ویرایشگر یونیتی",
    "disconnected": "قطع اتصال شبیه‌سازی شد", "error": "خطای دریافت وضعیت شبیه‌سازی شد",
    "unknown": "وضعیت فعلی در دسترس نیست", "retry": "دریافت دوباره وضعیت تمرین", "back": "بازگشت به رنک",
    "cancelled": "صف بدون جریمه لغو شد", "invite-accepted": "هر دو بازیکن موافقت کردند",
    "join": "ورود به صف تمرینی", "leader-joins": "دعوت‌کننده می‌تواند تیم را وارد صف کند",
    "invite-pending": "دعوت منتظر پاسخ است", "withdraw": "پس گرفتن دعوت", "accept": "پذیرش دعوت", "decline": "رد دعوت",
    "invite-declined": "هم‌تیمی دعوت را رد کرد", "invite-withdrawn": "دعوت پس گرفته شد",
    "duo-only": "این تیم دو نفره است. برای گروه بزرگ‌تر، میز خصوصی بسازید.", "invite": "دعوت هم‌تیمی تمرینی",
    "wait": "زمان انتظار به ثانیه", "wider": "دامنه جست‌وجو در همین حالت گسترده‌تر شد",
    "offer": "شبیه‌سازی پیدا شدن مسابقه", "cancel": "لغو صف", "complete": "هر چهار بازیکن آماده‌اند. تمرین تمام شد.",
    "ready-declined": "یکی از بازیکنان مسابقه را رد کرد", "expired": "مهلت اعلام آمادگی تمام شد",
    "remaining": "ثانیه باقی‌مانده", "ready": "آماده‌ام", "decline-ready": "رد مسابقه", "answered": "این بازیکن آمادگی خود را ثبت کرد",
    "restart": "شروع تمرین تازه", "requeue": "بازگرداندن درخواست واجد شرایط به صف",
    "disconnect": "شبیه‌سازی قطع اتصال", "fail": "شبیه‌سازی خطای دریافت وضعیت", "n99plus": "بیش از ۹۹",
}
RANKED_REHEARSAL_LABELS.update({f"n{i}": str(i).translate(DIGITS) for i in range(100)})
RANKED_REHEARSAL_LABELS.update({f"ready-{i}": f"آماده {i} از 4".translate(DIGITS) for i in range(5)})
RANKED_REHEARSAL_LABELS.update({f"seat-{i}": f"صندلی فعال {i + 1}".translate(DIGITS) for i in range(4)})
RANKED_REHEARSAL_LABELS.update({f"use-{i}": f"صندلی {i + 1}".translate(DIGITS) for i in range(4)})

ROYAL_REHEARSAL_LABELS = {
    "Royal Legacy": "میراث پادشاهان", "Royal Legacy rehearsal": "تمرین میراث پادشاهان",
    "The Broken Crown": "تاج شکسته", "Hall of Forgotten Kings": "تالار پادشاهان فراموش‌شده",
    "Sea portrait": "پرتره دریا", "Desert portrait": "پرتره صحرا", "Forest portrait": "پرتره جنگل",
    "Editor rehearsal": "تمرین در ویرایشگر یونیتی", "Editor rehearsal · sample records only": "تمرین یونیتی با داده‌های نمونه",
    "Sample match result": "نتیجه مسابقه نمونه", "Restoration": "بازسازی", "Cosmetic claim": "دریافت جایزه ظاهری",
    "Showcase": "ویترین افتخارات", "Season archive": "آرشیو فصل‌ها", "Secret room": "اتاق راز", "Puzzle result": "نتیجه معما",
    "Back to story preview": "بازگشت به پیش‌نمایش داستان", "Back": "بازگشت", "Record a sample win": "ثبت برد نمونه",
    "Choose a collection to set your focus": "مجموعه‌ای را برای ادامه انتخاب کنید", "Restored": "بازسازی‌شده",
    "Locked": "قفل", "In progress": "در حال تکمیل", "Available": "در دسترس",
    "Collection reward · cosmetic": "جایزه ظاهری مجموعه", "Finish the sample Crown first": "ابتدا تاج نمونه را بازسازی کنید",
    "View cosmetic claim": "مشاهده وضعیت جایزه ظاهری", "Sample clue found in this portrait": "در این پرتره یک سرنخ نمونه پیدا شد",
    "Set as focus": "انتخاب این مجموعه", "Current focus": "مجموعه انتخاب‌شده", "One sample piece recorded": "یک قطعه نمونه ثبت شد",
    "View restoration": "نمایش بازسازی", "Continue to collection": "ادامه به مجموعه", "Skip to claim": "رفتن به دریافت جایزه",
    "Submit sample claim": "درخواست جایزه نمونه", "Sample claim pending": "درخواست نمونه در انتظار تأیید",
    "Sample claim received": "جایزه نمونه دریافت شد", "Claim a completed collection to preview its artwork": "برای نمایش اثر، جایزه یک مجموعه کامل را دریافت کنید",
    "Fiction": "افسانه‌ای", "Showcase hidden": "ویترین پنهان است", "Hide showcase": "پنهان‌کردن ویترین",
    "Show sample artwork": "نمایش اثر نمونه", "Read-only sample archive": "آرشیو نمونه برای مشاهده",
    "View latest sample season": "نمایش جدیدترین فصل نمونه", "View earlier sample season": "نمایش فصل قبلی نمونه",
    "Earlier sample season": "فصل قبلی نمونه", "Latest sample season": "جدیدترین فصل نمونه",
    "Sea portrait · 1 / 3": "پرتره دریا، ۱ از ۳", "The Broken Crown · 2 / 3": "تاج شکسته، ۲ از ۳",
    "Restore the Crown and all three portraits": "تاج و هر سه پرتره را بازسازی کنید", "View puzzle result": "نمایش نتیجه معما",
    "Choose symbols in order, or drag to the sequence": "نمادها را به‌ترتیب انتخاب کنید یا به ردیف بکشید",
    "Root": "ریشه", "Wave": "موج", "Wind": "باد", "Empty": "خالی", "Clear sequence": "پاک‌کردن ردیف",
    "Hide clue": "پنهان‌کردن سرنخ", "Free clue": "سرنخ رایگان", "Sample clue · water comes before the roots": "سرنخ نمونه، آب پیش از ریشه می‌آید",
    "Check sequence": "بررسی ترتیب", "Sample secret uncovered": "راز نمونه کشف شد", "Sequence did not match": "ترتیب درست نیست",
    "The sample chapter is available": "فصل نمونه در دسترس است", "Try again without spending pieces or coins": "دوباره تلاش کنید، بدون مصرف قطعه یا سکه",
    "Return to Hall": "بازگشت به تالار", "Try again": "تلاش دوباره",
}
ROYAL_REHEARSAL_LABELS.update({f"{i} / 3": f"{i} از 3".translate(DIGITS) for i in range(4)})

def build(font_path: Path, output: Path, labels=LABELS, basename="MatchStatusFa", font_size=40, dense=False) -> None:
    if not features.check("raqm"):
        raise SystemExit("Pillow libraqm is required for Persian shaping")
    font = ImageFont.truetype(str(font_path), font_size, layout_engine=ImageFont.Layout.RAQM)
    width, max_height, pad = 1024, 1024, 6
    atlas = Image.new("RGBA", (width, max_height))
    draw = ImageDraw.Draw(atlas)
    x = y = pad
    row_height = 0
    entries = []
    ordered = list(labels.items())
    if dense:
        # First-fit decreasing shelves reduce unused space for long UI sentences.
        def cell_width(item):
            b = draw.textbbox((0, 0), item[1], font=font, direction="rtl", language="fa")
            return b[2] - b[0] + 4 + pad
        shelves = []
        for item in sorted(ordered, key=cell_width, reverse=True):
            needed = cell_width(item)
            for shelf in shelves:
                if shelf[0] + needed <= width - pad:
                    shelf[0] += needed
                    shelf[1].append(item)
                    break
            else:
                shelves.append([needed, [item]])
        ordered = [item for _, shelf in shelves for item in shelf]
    for key, label in ordered:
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
    atlas.save(output / (basename + ".png"), optimize=True)
    # Unity texture UV origin is bottom-left, unlike Pillow.
    (output / (basename + "Rects.txt")).write_text(
        "".join(f"{key}|{x}|{height-y-h}|{w}|{h}\n" for key, x, y, w, h in entries),
        encoding="utf-8",
    )

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--font", type=Path, required=True)
    parser.add_argument("--output", type=Path, default=Path(
        "unity/Assets/Hokmnameh/Resources/Hokmnameh"))
    parser.add_argument("--atlas", choices=("match", "lan", "discovery", "invitation", "practice-keyboard", "practice-turn-rule", "table-felt", "lan-join-progress", "academy-starter", "decision-coach", "arena-practice", "editor-rehearsals"), default="match")
    args = parser.parse_args()
    if args.atlas == "lan":
        build(args.font, args.output, LAN_LABELS, "LanExitFa", font_size=32, dense=True)
    elif args.atlas == "discovery":
        build(args.font, args.output, DISCOVERY_LABELS, "LanDiscoveryFa", font_size=32, dense=True)
    elif args.atlas == "invitation":
        build(args.font, args.output, INVITATION_LABELS, "LanInvitationFa", font_size=32, dense=True)
    elif args.atlas == "practice-keyboard":
        build(args.font, args.output, PRACTICE_KEYBOARD_LABELS, "PracticeKeyboardFa", font_size=32)
    elif args.atlas == "practice-turn-rule":
        build(args.font, args.output, PRACTICE_TURN_RULE_LABELS, "PracticeTurnRuleFa", font_size=32, dense=True)
    elif args.atlas == "table-felt":
        build(args.font, args.output, TABLE_FELT_LABELS, "TableFeltOptionsFa", font_size=32, dense=True)
    elif args.atlas == "lan-join-progress":
        build(args.font, args.output, LAN_JOIN_PROGRESS_LABELS, "LanJoinProgressFa", font_size=32, dense=True)
    elif args.atlas == "academy-starter":
        build(args.font, args.output, ACADEMY_STARTER_LABELS, "AcademyStarterFa", font_size=32, dense=True)
    elif args.atlas == "decision-coach":
        build(args.font, args.output, DECISION_COACH_LABELS, "DecisionCoachFa", font_size=32, dense=True)
    elif args.atlas == "arena-practice":
        build(args.font, args.output, ARENA_PRACTICE_LABELS, "ArenaPracticeFa", font_size=32, dense=True)
    elif args.atlas == "editor-rehearsals":
        build(args.font, args.output, RANKED_REHEARSAL_LABELS, "RankedRehearsalFa", font_size=32, dense=True)
        build(args.font, args.output, ROYAL_REHEARSAL_LABELS, "RoyalRehearsalFa", font_size=32, dense=True)
        (args.output / "RoyalRehearsalFaLabels.txt").write_text(
            "".join(f"{key}|{label}\n" for key, label in ROYAL_REHEARSAL_LABELS.items()), encoding="utf-8")
    else:
        build(args.font, args.output)

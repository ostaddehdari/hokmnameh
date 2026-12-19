"""Build fixed social-screen labels using an OFL Noto Sans Arabic font and RAQM.
Usage: python tooling/ui/build_social_fa.py --font /path/to/NotoSansArabic-Bold.ttf --out unity/Assets/Hokmnameh/Resources/Hokmnameh
"""
import argparse
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont, features

LABELS = {
    "Social":"اجتماعی","Friends":"دوستان","Clubs":"باشگاه‌ها","Rankings":"رتبه‌بندی",
    "Country":"کشور","Province":"استان","City":"شهر","Cups":"کاپ","Wins":"برد","Win rate":"درصد برد",
    "Rank":"رتبه","Player":"بازیکن","Previous":"قبلی","Next":"بعدی","More":"بیشتر",
    "First page":"صفحهٔ اول","Top 100 only":"فقط صد نفر برتر","Loading":"در حال دریافت",
    "Verified data is unavailable":"دادهٔ تأییدشده در دسترس نیست","No results":"نتیجه‌ای نیست",
    "Relationships":"ارتباط‌ها","Your clubs":"باشگاه‌های شما","Club consent":"رضایت باشگاه",
    "Blocked":"مسدود","Incoming":"درخواست دریافتی","Outgoing":"درخواست ارسالی","Friend":"دوست",
    "No connection":"بدون ارتباط","Leader":"سرپرست","Member":"عضو","Invitation":"دعوت",
    "Relationship":"ارتباط","Public alias":"شناسهٔ عمومی","Back to friends":"بازگشت به دوستان",
    "Opted in":"موافقت شده","Not opted in":"موافقت نشده","Back to clubs":"بازگشت به باشگاه‌ها",
    "Members":"اعضا","Refresh":"تازه‌سازی","Back to dashboard":"بازگشت به داشبورد",
    "Accept":"پذیرش","Decline":"رد درخواست","Request":"درخواست دوستی","Cancel request":"لغو درخواست",
    "Remove friend":"حذف دوست","Block":"مسدودکردن","Unblock":"رفع مسدودی","Enable club pilot":"فعال‌سازی آزمایشی باشگاه",
    "Withdraw consent":"لغو رضایت","Create club":"ساخت باشگاه","Leave club":"خروج از باشگاه",
    "Confirm":"تأیید","Cancel":"انصراف","Confirm action":"تأیید درخواست",
    "Command unconfirmed":"نتیجهٔ درخواست تأیید نشد","Invite friend":"دعوت دوست",
}
def main():
    ap=argparse.ArgumentParser();ap.add_argument("--font", required=True);ap.add_argument("--out",required=True)
    args=ap.parse_args();assert features.check("raqm")
    out=Path(args.out);out.mkdir(parents=True,exist_ok=True)
    W,H=1024,1024;cw,ch=256,64
    image=Image.new("RGBA",(W,H));draw=ImageDraw.Draw(image);lines=[]
    for i,(key,value) in enumerate(LABELS.items()):
        x=(i%4)*cw;y=(i//4)*ch
        for size in range(41,16,-1):
            font=ImageFont.truetype(args.font,size,layout_engine=ImageFont.Layout.RAQM)
            box=draw.textbbox((0,0),value,font=font,direction="rtl",language="fa")
            w,h=box[2]-box[0],box[3]-box[1]
            if w<=cw-12 and h<=ch-12:break
        assert w<=cw-12 and h<=ch-12 and y+ch<=H
        a=x+(cw-w)//2;b=y+(ch-h)//2
        draw.text((a-box[0],b-box[1]),value,font=font,direction="rtl",language="fa",fill=(255,255,255,255))
        lines.append(f"{key}|{a-3}|{H-(b+h+3)}|{w+6}|{h+6}")
    image.save(out/"SocialFa.png",optimize=True)
    (out/"SocialFaRects.txt").write_text("\n".join(lines)+"\n",encoding="utf-8")
    (out/"SocialFaLabels.txt").write_text("\n".join(f"{k}|{v}" for k,v in LABELS.items())+"\n",encoding="utf-8")
if __name__=="__main__":main()

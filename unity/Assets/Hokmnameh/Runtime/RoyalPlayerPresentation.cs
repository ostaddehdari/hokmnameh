#nullable disable
#pragma warning disable 0649
using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;

namespace Hokmnameh.Unity
{
    [Serializable] internal sealed class RoyalPlayerSample
    {
        public int schemaVersion;
        public long focusVersion;
        public bool claimCommandEnabled;
        public RoyalOwnShowcaseSample showcase;
        public RoyalHallSample hall;
        internal RoyalHallSample Hall=>hall?.Valid()==true?hall:null;
        internal RoyalOwnShowcaseSample Showcase=>showcase?.Valid()==true?showcase:null;
        public RoyalPlayerCollectionSample[] collections;
        internal bool Valid()
        {
            if(schemaVersion!=1||focusVersion<0||collections==null||collections.Length>64)return false;
            var keys=new HashSet<string>(StringComparer.Ordinal);int focused=0;
            foreach(var c in collections)
            {
                if(c==null||!c.Valid()||!keys.Add(c.collectionId+"\n"+c.revision))return false;
                if(c.focused)focused++;
            }
            return focused<=1&&(focusVersion!=0||focused==0);
        }
    }

    [Serializable] internal sealed class RoyalHallSample
    {
        public string puzzleId,revision,status,hintFa,hintEn,rewardStatus;
        public int completed,clues;
        public string[] symbols;
        internal static bool Id(string s)=>!string.IsNullOrEmpty(s)&&s.Length<=128&&
            s.All(c=>c>='a'&&c<='z'||c>='A'&&c<='Z'||c>='0'&&c<='9'||c=='-'||c=='_'||c=='.');
        internal static bool Symbol(string s)=>s=="Root"||s=="Wave"||s=="Wind";
        private static bool Hint(string s)=>DisplayLabelPolicy.IsSafe(s,240);
        internal static bool Sequence(string[] values)=>values!=null&&values.Length==3&&values.All(Symbol)&&values.Distinct().Count()==3;
        internal bool Same(RoyalHallSample other)=>other!=null&&puzzleId==other.puzzleId&&revision==other.revision;
        internal bool Valid()
        {
            if(!Id(puzzleId)||!Id(revision)||completed<0||completed>4||clues<0||clues>3||symbols==null)return false;
            if(status=="Available")return completed==4&&clues==3&&symbols.SequenceEqual(new[]{"Root","Wave","Wind"})&&
                Hint(hintFa)&&Hint(hintEn)&&rewardStatus=="Unavailable";
            if(symbols.Length!=0||!string.IsNullOrEmpty(hintFa)||!string.IsNullOrEmpty(hintEn))return false;
            return status=="Locked"&&rewardStatus=="Unavailable"||
                status=="Solved"&&completed==4&&clues==3&&(rewardStatus=="Pending"||rewardStatus=="Claimed");
        }
    }
    [Serializable] internal sealed class RoyalHallAttemptSample
    {
        public string puzzleId,revision,status;
        internal bool ValidFor(RoyalHallSample sample)=>sample?.Valid()==true&&sample.status=="Available"&&
            puzzleId==sample.puzzleId&&revision==sample.revision&&(status=="Incorrect"||status=="Solved");
    }
    // Solved is a terminal command receipt, not an entitlement or claim.
    // Keep that pending-refresh fence across modal navigation and transient
    // missing snapshots; never carry it across authenticated session scopes.
    internal sealed class RoyalHallSolvedFence
    {
        private const int MaximumSealedKeys=64;
        private Guid _scope;
        private string _owner,_puzzle,_revision;
        private readonly HashSet<(string Puzzle,string Revision)> _sealed=new HashSet<(string,string)>();
        private bool _saturated;
        internal void SetScope(Guid scope)
        {
            if(scope==_scope)return;
            _scope=scope;ClearKey();
        }
        internal bool IsScope(Guid scope)=>scope!=Guid.Empty&&scope==_scope;
        private void ClearKey(){_owner=_puzzle=_revision=null;_sealed.Clear();_saturated=false;}
        private void Seal(string puzzle,string revision)
        {
            var key=(puzzle,revision);
            if(_sealed.Contains(key))return;
            // Do not evict an exact solved key and reopen a stale Available
            // projection. Saturation is only a local unavailable fence until
            // a new authenticated scope; never a new solved/entitled state.
            if(_sealed.Count>=MaximumSealedKeys){_saturated=true;return;}
            _sealed.Add(key);
        }
        private bool Matches(string owner,RoyalHallSample hall)=>_scope!=Guid.Empty&&
            !string.IsNullOrEmpty(owner)&&_owner==owner&&hall?.Valid()==true&&
            hall.puzzleId==_puzzle&&hall.revision==_revision;
        internal void Observe(string owner,RoyalHallSample hall)
        {
            if(_scope==Guid.Empty||string.IsNullOrEmpty(owner))return;
            if(_owner!=owner){ClearKey();_owner=owner;}
            // Missing/malformed projections cannot reopen a solved attempt.
            if(hall?.Valid()!=true)return;
            if(!Matches(owner,hall)){_puzzle=hall.puzzleId;_revision=hall.revision;}
            if(hall.status=="Solved")Seal(hall.puzzleId,hall.revision);
        }
        internal bool Record(Guid scope,string owner,RoyalHallSample hall,RoyalHallAttemptSample receipt)
        {
            if(!IsScope(scope)||!Matches(owner,hall)||
                receipt?.ValidFor(hall)!=true||receipt.status!="Solved")return false;
            Seal(hall.puzzleId,hall.revision);return true;
        }
        internal bool Pending(string owner,RoyalHallSample hall)=>Matches(owner,hall)&&hall.status=="Available"&&
            (_saturated||_sealed.Contains((hall.puzzleId,hall.revision)));
    }

    // Native accessibility callbacks can arrive after the old modal was replaced,
    // hidden by a safe-area change, or its button disabled.
    internal static class RoyalPanelInputPolicy
    {
        internal static bool CanInvokeAction(bool sameHierarchy,bool puzzleMode,bool activePane,bool interactable)=>
            LobbyPresentationPolicy.CanInvokeModalAction(sameHierarchy,puzzleMode,activePane)&&interactable;

        internal static bool CanInvokeAccountMutation(bool sameHierarchy,bool activeModal,bool activePane,
            bool interactable,bool sameAccountSnapshot,bool accountPresent)=>
            CanInvokeAction(sameHierarchy,activeModal,activePane,interactable)&&sameAccountSnapshot&&accountPresent;

        internal static int VisualColumn(int logical, bool rtl) =>
            logical >= 0 && logical < 3 ? (rtl ? 2 - logical : logical) : -1;

        internal static string SlotLabel(int logical, string symbol, bool rtl)
        {
            if (logical < 0 || logical >= 3) return "";
            if (!RoyalHallSample.Symbol(symbol)) symbol = "Empty";
            if (!rtl) return "Slot " + (logical + 1) + ": " + symbol;
            string translated = symbol == "Root" ? "ریشه" : symbol == "Wave" ? "موج" :
                symbol == "Wind" ? "باد" : "خالی";
            return "خانه " + LobbyAccountPresentation.DisplayNumber(logical + 1, true) + ": " + translated;
        }
    }

    // Presentation only. Bind exact server states to short logical Persian
    // words supported by the existing bounded font. Never infer ownership,
    // authorization or success from a translated label.
    internal static class RoyalUiWords
    {
        // Server-authored title/hint text is a literal, never a UI dictionary
        // key. An explicit approved translation takes precedence without a
        // second lookup, even when it happens to equal a fixed command label.
        internal static string ResolveLabel(string value,string explicitLogical,bool persian,bool literal,
            IReadOnlyDictionary<string,string> atlasNames)
        {
            if(explicitLogical!=null)return explicitLogical;
            if(!persian||literal)return value;
            return Persian(value)??LobbyPresentationPolicy.ResolveUiLabel(value,persian,false,atlasNames);
        }

        internal static string Persian(string value)
        {
            switch(value)
            {
                // Fixed existing story / puzzle labels, also usable when the
                // imported atlas is absent and native accessibility needs text.
                case "Royal Legacy": return "میراث پادشاهان";
                case "The Broken Crown": return "تاج شکسته";
                case "Hall of Forgotten Kings": return "تالار پادشاهان فراموش‌شده";
                case "Showcase": return "ویترین افتخارات";
                case "Season archive": return "آرشیو فصل‌ها";
                case "Secret room": return "اتاق راز";
                case "Fiction": return "افسانه‌ای";
                case "Back": return "بازگشت";
                case "Back to story preview": return "بازگشت به پیش‌نمایش داستان";
                case "Restore the Crown and all three portraits": return "تاج و هر سه پرتره را بازسازی کنید";
                case "View puzzle result": return "نمایش نتیجه معما";
                case "Choose symbols in order, or drag to the sequence": return "نمادها را به‌ترتیب انتخاب کنید یا به ردیف بکشید";
                case "Root": return "ریشه";
                case "Wave": return "موج";
                case "Wind": return "باد";
                case "Empty": return "خالی";
                case "Clear sequence": return "پاک‌کردن ردیف";
                case "Hide clue": return "پنهان‌کردن سرنخ";
                case "Free clue": return "سرنخ رایگان";
                case "Check sequence": return "بررسی ترتیب";
                case "Sequence did not match": return "ترتیب درست نیست";
                case "Try again without spending pieces or coins": return "دوباره تلاش کنید بدون مصرف قطعه یا سکه";
                case "Return to Hall": return "بازگشت به تالار";
                case "Archive unavailable": return "آرشیو در دسترس نیست";
                case "Read-only archive": return "آرشیو فقط خواندنی";
                case "Cached archive · read-only": return "آرشیو ذخیره شده فقط خواندنی";
                case "No past season progress": return "پیشرفت گذشته ثبت نشده";
                case "Showcase consent active": return "مجوز نمایش ویترین فعال است";
                case "Showcase hidden": return "ویترین پنهان است";
                case "Selected": return "انتخاب شده";
                case "Not selected": return "انتخاب نشده";
                case "No published collection": return "مجموعه‌ای منتشر نشده";
                case "Progress and rewards are not live": return "پیشرفت و پاداش در دسترس نیستند";
                case "Current focus": return "مجموعه انتخاب شده";
                case "Set as focus": return "انتخاب این مجموعه";
                case "Claim cosmetic": return "دریافت جایزه ظاهری";
                case "Remove artwork": return "حذف اثر از ویترین";
                case "Select and authorize artwork": return "انتخاب و اجازه نمایش اثر";
                case "Hide showcase": return "پنهان کردن ویترین";
                case "Next": return "بعدی";
                case "Solved": return "حل شده";
                case "Locked": return "قفل شده";
                case "Restored": return "بازسازی شده";
                case "In progress": return "در حال تکمیل";
                case "Available": return "در دسترس";
                case "Unavailable": return "در دسترس نیست";
                case "ExistingProgressOnly": return "فقط پیشرفت ثبت شده";
                case "ExistingProgressMayContinue": return "ادامه پیشرفت قبلی مجاز است";
                case "Open": return "باز";
                case "Permanent": return "همیشگی";
                case "Seasonal": return "فصلی";
                case "Active": return "فعال";
                case "Paused": return "متوقف";
                case "Archived": return "آرشیو شده";
                case "Avatar": return "تصویر بازیکن";
                case "CardBack": return "پشت کارت";
                case "Table": return "طرح میز";
                case "Frame": return "قاب";
                case "Emote": return "نماد واکنش";
                case "Title": return "عنوان";
                case "Badge": return "نشان";
                default: return null;
            }
        }

        internal static string ClaimPersian(string status)
        {
            switch(status)
            {
                case "Unavailable": return "جایزه ظاهری در دسترس نیست";
                case "Entitled": return "جایزه ظاهری قابل درخواست";
                case "Pending": return "جایزه ظاهری در انتظار تأیید";
                case "Claimed": return "جایزه ظاهری دریافت شده";
                default: return null;
            }
        }

        internal static string Pager(int current,int total,bool pieces,bool fa)
        {
            if(total<1||total>64||current<1||current>total)return LobbyPresentationPolicy.UnknownValue;
            string label=pieces?(fa?"قطعات":"Pieces"):(fa?"بعدی":"Next");
            return label+" "+LobbyAccountPresentation.DisplayNumber(current,fa)+" / "+
                LobbyAccountPresentation.DisplayNumber(total,fa);
        }
        internal static string Availability(RoyalPlayerCollectionSample item,bool fa)
        {
            if(item?.Valid()!=true)return LobbyPresentationPolicy.UnknownValue;
            string period=fa?Persian(item.period):item.period;
            string middle=string.IsNullOrEmpty(item.seasonId)?(fa?Persian(item.lifecycle):item.lifecycle):item.seasonId;
            string access=fa?Persian(item.access):item.access;
            if(period==null||middle==null||access==null)return LobbyPresentationPolicy.UnknownValue;
            return period+" · "+middle+" · "+access;
        }
        internal static string SlotOwnership(int index,bool owned,bool fa)
        {
            if(index<1||index>64)return LobbyPresentationPolicy.UnknownValue;
            return (fa?"قطعه ":"Piece ")+LobbyAccountPresentation.DisplayNumber(index,fa)+
                (owned?(fa?" موجود":" owned"):(fa?" ناموجود":" missing"));
        }
        internal static string SelectedCount(int count,bool fa)
        {
            if(count<0||count>12)return LobbyPresentationPolicy.UnknownValue;
            return fa?"انتخاب شده "+LobbyAccountPresentation.DisplayNumber(count,true)+" از ۱۲":"Selected: "+count+" / 12";
        }
    }

    // A second finger or delayed drag-end cannot commit a different pointer's
    // local draft. Cancel on rebuild, hide or device input interruption.
    internal sealed class RoyalHallDragFence
    {
        private bool _active;
        private int _pointer;
        internal bool Begin(int pointer, bool primary)
        {
            if (_active || !primary) return false;
            _active = true; _pointer = pointer; return true;
        }
        internal bool Owns(int pointer) => _active && pointer == _pointer;
        internal bool End(int pointer, bool inside)
        {
            if (!Owns(pointer)) return false;
            _active = false;
            return inside;
        }
        internal void Cancel() => _active = false;
    }

    // No answer or reward logic. A drag and a tap feed the same bounded input.
    internal sealed class RoyalHallSequence
    {
        private readonly List<string> _values=new List<string>(3);
        internal string[] Values=>_values.ToArray();
        internal bool Ready=>RoyalHallSample.Sequence(Values);
        internal bool Add(string symbol)
        {
            if(!RoyalHallSample.Symbol(symbol)||_values.Count>=3||_values.Contains(symbol))return false;
            _values.Add(symbol);return true;
        }
        internal void Clear()=>_values.Clear();
    }
    [Serializable] internal sealed class RoyalShowcaseKeySample
    {
        public string id,revision;
        internal bool Valid()=>!string.IsNullOrEmpty(id)&&id.Length<=128&&!string.IsNullOrEmpty(revision)&&revision.Length<=128&&
            id.All(Safe)&&revision.All(Safe);
        private static bool Safe(char c)=>c>='a'&&c<='z'||c>='A'&&c<='Z'||c>='0'&&c<='9'||c=='-'||c=='_'||c=='.';
        internal bool Matches(RoyalPlayerCollectionSample item)=>id==item.collectionId&&revision==item.revision;
    }
    [Serializable] internal sealed class RoyalOwnShowcaseSample
    {
        public long version,profileVersion;
        public bool visible;
        public RoyalShowcaseKeySample[] selected;
        internal bool Valid()=>version>=0&&profileVersion>0&&selected!=null&&selected.Length<=12&&
            selected.All(k=>k!=null&&k.Valid())&&selected.Select(k=>k.id+"\n"+k.revision).Distinct().Count()==selected.Length&&
            (!visible||selected.Length>0)&& (version!=0||selected.Length==0);
        // Consent state is not a guarantee of public artwork visibility.
        internal RoyalShowcaseKeySample[] Toggle(RoyalPlayerCollectionSample item)
        {
            if(!Valid()||!visible&&selected.Length>0||item==null||!item.Valid()||!item.completed||item.ownedPieces.Length!=item.pieces.Length)return null;
            if(selected.Any(k=>k.Matches(item)))return selected.Where(k=>!k.Matches(item)).ToArray();
            if(selected.Length>=12)return null;
            return selected.Concat(new[]{new RoyalShowcaseKeySample{id=item.collectionId,revision=item.revision}}).ToArray();
        }
    }
    [Serializable] internal sealed class RoyalPlayerCollectionSample
    {
        public string collectionId,revision,titleFa,titleEn,classificationFa,classificationEn,artworkKey,rewardKind,rewardAsset;
        public string lifecycle,period,seasonId,access,claimStatus;
        public string[] pieces,ownedPieces;
        public bool completed,entitled,focused,canSelect;
        private static bool Id(string s)=>!string.IsNullOrEmpty(s)&&s.Length<=128&&s.All(c=>c>='a'&&c<='z'||c>='A'&&c<='Z'||c>='0'&&c<='9'||c=='-'||c=='_'||c=='.');
        internal bool Valid()
        {
            return Id(collectionId)&&Id(revision)&&Id(artworkKey)&&Id(rewardAsset)&&
                DisplayLabelPolicy.IsSafe(titleFa,160)&&DisplayLabelPolicy.IsSafe(titleEn,160)&&
                classificationFa=="افسانه‌ای"&&classificationEn=="Fiction"&&
                (rewardKind=="Avatar"||rewardKind=="CardBack"||rewardKind=="Table"||rewardKind=="Frame"||rewardKind=="Emote"||rewardKind=="Title"||rewardKind=="Badge")&&
                (lifecycle=="Active"||lifecycle=="Paused"||lifecycle=="Archived")&&
                (period=="Permanent"&&string.IsNullOrEmpty(seasonId)||period=="Seasonal"&&Id(seasonId))&&
                (access=="Unavailable"||access=="ExistingProgressOnly"||access=="ExistingProgressMayContinue"||access=="Open")&&
                (!canSelect||lifecycle=="Active"&&(access=="Open"||access=="ExistingProgressMayContinue"))&&
                pieces!=null&&pieces.Length>=1&&pieces.Length<=64&&pieces.All(Id)&&pieces.Distinct().Count()==pieces.Length&&
                ownedPieces!=null&&ownedPieces.Distinct().Count()==ownedPieces.Length&&ownedPieces.All(p=>pieces.Contains(p))&&
                ownedPieces.SequenceEqual(pieces.Where(ownedPieces.Contains))&&
                completed==entitled&&(claimStatus=="Unavailable"&&!entitled||entitled&&(claimStatus=="Entitled"||claimStatus=="Pending"||claimStatus=="Claimed"));
        }
        internal bool CanClaim=>entitled&&completed&&ownedPieces.Length==pieces.Length&&claimStatus=="Entitled";
        internal string State=>ownedPieces.Length==pieces.Length&&completed?"Restored":ownedPieces.Length>0?"In progress":canSelect?"Available":"Locked";
        internal string Progress(bool fa)=>LobbyAccountPresentation.DisplayNumber(ownedPieces.Length,fa)+" / "+LobbyAccountPresentation.DisplayNumber(pieces.Length,fa);
        internal bool Owns(int index)=>index>=0&&index<pieces.Length&&ownedPieces.Contains(pieces[index]);
    }

    // Only the own-account's already observed historical season metadata and
    // progress counts enter this in-memory projection. It cannot issue claims,
    // change Focus, publish artwork, infer a season from the client clock, or
    // retain a bearer, puzzle answer or private peer data.
    internal sealed class RoyalArchiveEntry
    {
        internal readonly string CollectionId,Revision,Season,TitleEn,TitleFa,State,Access;
        internal readonly int Owned,Total;
        internal RoyalArchiveEntry(RoyalPlayerCollectionSample c)
        {
            CollectionId=c.collectionId;Revision=c.revision;Season=c.seasonId;
            TitleEn=c.titleEn;TitleFa=c.titleFa;State=c.State;Access=c.access;
            Owned=c.ownedPieces.Length;Total=c.pieces.Length;
        }
        internal string Progress(bool fa)=>LobbyAccountPresentation.DisplayNumber(Owned,fa)+" / "+
            LobbyAccountPresentation.DisplayNumber(Total,fa);
    }

    internal sealed class RoyalArchiveSample
    {
        internal readonly string ObservedAtUtc;
        internal readonly IReadOnlyList<RoyalArchiveEntry> Entries;
        internal RoyalArchiveSample(string at,RoyalArchiveEntry[] entries){ObservedAtUtc=at;Entries=Array.AsReadOnly(entries);}
    }

    internal sealed class RoyalArchiveCache
    {
        private Guid _owner;
        private RoyalArchiveSample _sample;
        internal void Clear(){_owner=Guid.Empty;_sample=null;}

        // The Launcher separately fences endpoint, authenticated account and
        // bearer; this additional owner fence is intentionally not persistent.
        internal void Accept(Guid actor,LobbyAccountSample source)
        {
            Clear();
            if(source?.ValidFor(actor)!=true||source.royal?.Valid()!=true||
                !DateTimeOffset.TryParse(source.serverTime,CultureInfo.InvariantCulture,DateTimeStyles.None,out var instant)||
                instant.Offset!=TimeSpan.Zero)return;
            int present=instant.Year*4+(instant.Month-1)/3+1;
            var entries=source.royal.collections.Where(c=>c.period=="Seasonal"&&
                Quarter(c.seasonId,out int period)&&period<present&&c.access!="Open"&&
                (c.ownedPieces.Length>0||c.completed||c.focused))
                .OrderByDescending(c=>c.seasonId,StringComparer.Ordinal)
                .ThenBy(c=>c.collectionId,StringComparer.Ordinal).ThenBy(c=>c.revision,StringComparer.Ordinal)
                .Select(c=>new RoyalArchiveEntry(c)).ToArray();
            _owner=actor;_sample=new RoyalArchiveSample(source.serverTime,entries);
        }
        internal RoyalArchiveSample Read(Guid actor)=>actor!=Guid.Empty&&actor==_owner?_sample:null;
        private static bool Quarter(string value,out int ordinal)
        {
            ordinal=0;
            if(value==null||value.Length!=7||value[4]!='-'||value[5]!='Q'||value[6]<'1'||value[6]>'4')return false;
            int year=0;
            for(int i=0;i<4;i++){if(value[i]<'0'||value[i]>'9')return false;year=year*10+value[i]-'0';}
            if(year==0)return false;
            ordinal=year*4+value[6]-'0';return true;
        }
    }

}



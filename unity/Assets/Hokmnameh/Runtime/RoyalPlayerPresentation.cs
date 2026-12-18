#nullable disable
#pragma warning disable 0649
using System;
using System.Collections.Generic;
using System.Linq;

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
        private static bool Hint(string s)=>!string.IsNullOrWhiteSpace(s)&&s.Length<=240&&
            !s.Any(c=>char.IsControl(c)||c=='<'||c=='>'||c>='\u202a'&&c<='\u202e'||c>='\u2066'&&c<='\u2069');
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
    // Native accessibility callbacks can arrive after the old modal was replaced,
    // hidden by a safe-area change, or its button disabled.
    internal static class RoyalPanelInputPolicy
    {
        internal static bool CanInvoke(bool currentHierarchy, bool activeModal, bool activeControl,
            bool interactable, bool assistiveActive) =>
            currentHierarchy && activeModal && activeControl && interactable && assistiveActive;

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
                !string.IsNullOrWhiteSpace(titleFa)&&titleFa.Length<=160&&!string.IsNullOrWhiteSpace(titleEn)&&titleEn.Length<=160&&
                classificationFa=="افسانه‌ای"&&classificationEn=="Fiction"&&
                (rewardKind=="Avatar"||rewardKind=="CardBack"||rewardKind=="Table"||rewardKind=="Frame"||rewardKind=="Emote"||rewardKind=="Title"||rewardKind=="Badge")&&
                (lifecycle=="Active"||lifecycle=="Paused"||lifecycle=="Archived")&&
                (period=="Permanent"||period=="Seasonal"&&!string.IsNullOrWhiteSpace(seasonId))&&
                (access=="Unavailable"||access=="ExistingProgressOnly"||access=="ExistingProgressMayContinue"||access=="Open")&&
                (!canSelect||lifecycle=="Active"&&(access=="Open"||access=="ExistingProgressMayContinue"))&&
                pieces!=null&&pieces.Length>=1&&pieces.Length<=64&&pieces.All(Id)&&pieces.Distinct().Count()==pieces.Length&&
                ownedPieces!=null&&ownedPieces.Distinct().Count()==ownedPieces.Length&&ownedPieces.All(p=>pieces.Contains(p))&&
                completed==entitled&&(claimStatus=="Unavailable"&&!entitled||entitled&&(claimStatus=="Entitled"||claimStatus=="Pending"||claimStatus=="Claimed"));
        }
        internal bool CanClaim=>entitled&&completed&&ownedPieces.Length==pieces.Length&&claimStatus=="Entitled";
        internal string State=>ownedPieces.Length==pieces.Length&&completed?"Restored":ownedPieces.Length>0?"In progress":canSelect?"Available":"Locked";
        internal string Progress(bool fa)=>LobbyAccountPresentation.DisplayNumber(ownedPieces.Length,fa)+" / "+LobbyAccountPresentation.DisplayNumber(pieces.Length,fa);
        internal bool Owns(int index)=>index>=0&&index<pieces.Length&&ownedPieces.Contains(pieces[index]);
    }
}



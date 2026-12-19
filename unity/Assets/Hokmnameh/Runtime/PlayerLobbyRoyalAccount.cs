using System;
using System.Linq;
using System.Collections.Generic;
using UnityEngine.Accessibility;
using UnityEngine;
using UnityEngine.UI;

namespace Hokmnameh.Unity
{
    // Separate from the Editor's fabricated rehearsal. No client-side grant,
    // completion, ownership, or synthetic fallback. One collection and at most
    // sixteen ordered slots are rendered per page; no animated work per frame.
    public sealed partial class PlayerLobbyView
    {
        private RectTransform _royalAccountRoot;
        private Button _royalAccountFirst;
        private bool _royalAccountHall,_royalAccountShowcase,_royalAccountArchive;
        private RoyalArchiveSample _royalArchive;
        private bool _royalArchiveFresh;
        private int _royalAccountIndex,_royalPiecePage;
        private Action<LobbyAccountSample,RoyalPlayerCollectionSample> _submitRoyalFocus,_submitRoyalClaim;
        private Action<LobbyAccountSample,RoyalShowcaseKeySample[]> _modifyRoyalShowcase;
        private AccessibilityHierarchy _royalAccountAccessibility;
        private readonly Vector3[] _royalAccountCorners=new Vector3[4];
        private Texture2D _royalAccountFaAtlas;
        private readonly Dictionary<string,RectInt> _royalAccountFaRects=new Dictionary<string,RectInt>(StringComparer.Ordinal);
        private readonly Dictionary<string,string> _royalAccountFaNames=new Dictionary<string,string>(StringComparer.Ordinal);
        internal void BindRoyalShowcase(Action<LobbyAccountSample,RoyalShowcaseKeySample[]> action)=>_modifyRoyalShowcase=action;
        private void LoadRoyalAccountLabels()
        {
            if(_royalAccountFaAtlas!=null)return;
            _royalAccountFaAtlas=Resources.Load<Texture2D>("Hokmnameh/RoyalRehearsalFa");
            if(!TryReadLabels(_royalAccountFaAtlas,Resources.Load<TextAsset>("Hokmnameh/RoyalRehearsalFaRects"),_royalAccountFaRects))
                _royalAccountFaRects.Clear();
            var names=Resources.Load<TextAsset>("Hokmnameh/RoyalRehearsalFaLabels");
            if(names!=null)foreach(var row in names.text.Split(new[]{'\n','\r'},StringSplitOptions.RemoveEmptyEntries))
            {int i=row.IndexOf('|');if(i>0)_royalAccountFaNames[row.Substring(0,i)]=row.Substring(i+1);}
        }
        private void RoyalAccountAccessible(RectTransform control,string label,AccessibilityRole role,Action action=null,bool literal=false)
        {
            var hierarchy=_royalAccountAccessibility;
            if(hierarchy==null)return;
            label=RoyalUiWords.ResolveLabel(label,null,_persian,literal,_royalAccountFaNames);
            var node=hierarchy.AddNode(label,null);node.role=role;
            node.frameGetter=()=>
            {
                if(!ReferenceEquals(hierarchy,_royalAccountAccessibility)||_overlay!=LobbyOverlay.RoyalAccount||
                    control==null||!control.gameObject.activeInHierarchy)return Rect.zero;
                control.GetWorldCorners(_royalAccountCorners);
                Vector2 min=RectTransformUtility.WorldToScreenPoint(null,_royalAccountCorners[0]);
                Vector2 max=RectTransformUtility.WorldToScreenPoint(null,_royalAccountCorners[2]);
                return Rect.MinMaxRect(min.x,Screen.height-max.y,max.x,Screen.height-min.y);
            };
            if(action!=null)node.selected+=()=>
            {
                bool visible=control!=null&&control.gameObject.activeInHierarchy;
                bool enabled=visible&&control.TryGetComponent<Button>(out var button)&&button.IsInteractable();
                if(!LobbyPresentationPolicy.CanInvokeAccessibility(ReferenceEquals(hierarchy,_royalAccountAccessibility),
                    _overlay==LobbyOverlay.RoyalAccount,visible,enabled,
                    AssistiveSupport.isScreenReaderEnabled&&ReferenceEquals(AssistiveSupport.activeHierarchy,hierarchy)))return false;
                action();return true;
            };
        }
        private void UpdateRoyalAccountAccessibility()
        {
            if(_royalAccountAccessibility==null)return;
            bool visible=_overlay==LobbyOverlay.RoyalAccount&&_royalAccountRoot!=null&&_royalAccountRoot.gameObject.activeInHierarchy;
            if(visible&&AssistiveSupport.isScreenReaderEnabled)
            {
                if(AssistiveSupport.activeHierarchy!=_royalAccountAccessibility)
                    AssistiveSupport.activeHierarchy=_royalAccountAccessibility;
            }
            else if(AssistiveSupport.activeHierarchy==_royalAccountAccessibility)AssistiveSupport.activeHierarchy=null;
        }
        private void OpenRoyalShowcase()
        {
            if(_overlay!=LobbyOverlay.Legacy)return;
            _royalAccountPuzzle=false;_royalAccountArchive=false;_royalAccountShowcase=true;_royalAccountIndex=_royalPiecePage=0;
            _overlay=LobbyOverlay.RoyalAccount;ShowPage();RenderRoyalAccountPanel();
        }
        private void OpenRoyalArchive()
        {
            if(_overlay!=LobbyOverlay.Legacy)return;
            ResetRoyalPuzzle();_royalAccountPuzzle=false;_royalAccountShowcase=false;_royalAccountArchive=true;
            _royalAccountIndex=_royalPiecePage=0;_overlay=LobbyOverlay.RoyalAccount;ShowPage();RenderRoyalAccountPanel();
        }
        internal void SetRoyalArchive(RoyalArchiveSample sample,bool fresh)
        {
            if(ReferenceEquals(_royalArchive,sample)&&_royalArchiveFresh==fresh)return;
            _royalArchive=sample;_royalArchiveFresh=fresh;
            if(_overlay==LobbyOverlay.RoyalAccount&&_royalAccountArchive)RenderRoyalAccountPanel();
        }
        private RoyalPlayerSample RoyalAccountData=>_accountSnapshot?.royal?.Valid()==true?_accountSnapshot.royal:null;
        internal void BindRoyalFocus(Action<LobbyAccountSample,RoyalPlayerCollectionSample> action,
            Action<LobbyAccountSample,RoyalPlayerCollectionSample> claim){_submitRoyalFocus=action;_submitRoyalClaim=claim;}
        private void OpenRoyalAccount(bool hall)
        {
            _royalAccountPuzzle=false;_royalAccountArchive=false;_royalAccountShowcase=false;_royalAccountHall=hall;_royalAccountIndex=_royalPiecePage=0;
            _overlay=LobbyOverlay.RoyalAccount;ShowPage();RenderRoyalAccountPanel();
        }
        private void BackFromRoyalAccount()
        {
            if(_overlay!=LobbyOverlay.RoyalAccount)return;
            var returnTo=_royalAccountPuzzle?(_persian?_secretEntryFa:_secretEntry):
                _royalAccountArchive?(_persian?_archiveEntryFa:_archiveEntry):
                _royalAccountShowcase?(_persian?_showcaseEntryFa:_showcaseEntry):
                _royalAccountHall?(_persian?_hallEntryFa:_hallEntry):(_persian?_crownEntryFa:_crownEntry);
            ResetRoyalPuzzle();_royalAccountPuzzle=false;_royalAccountArchive=false;_royalAccountShowcase=false;
            _overlay=LobbyOverlay.Legacy;ShowPage();Focus(returnTo);
        }
        private void ClearRoyalAccountPanel()
        {
            if(_royalAccountAccessibility!=null&&AssistiveSupport.activeHierarchy==_royalAccountAccessibility)AssistiveSupport.activeHierarchy=null;
            _royalAccountAccessibility=null;
            if(_royalAccountRoot!=null){_royalAccountRoot.gameObject.SetActive(false);Destroy(_royalAccountRoot.gameObject);}
            _royalAccountRoot=null;_royalAccountFirst=null;
        }
        private void RenderRoyalAccountPanel()
        {
            ClearRoyalAccountPanel();
            var old=_buildingPersian;
            try
            {
                LoadRoyalAccountLabels();_royalAccountAccessibility=new AccessibilityHierarchy();
                var data=RoyalAccountData;
                var accountAtRender=_accountSnapshot;
                var hierarchy=_royalAccountAccessibility;
                _royalAccountRoot=OverlayFrame("Royal own account",_persian,out var pane);
                void Line(string value,float lower,float upper,int size=25,string spoken=null,bool approvedTranslation=false,
                    float left=.07f,float right=.93f,bool literal=false)
                {
                    var node=Place(pane,"Server text",left,lower,right,upper);
                    string logical=RoyalUiWords.ResolveLabel(value,spoken,_persian,literal,_royalAccountFaNames);
                    bool prefer=_persian&&(approvedTranslation||!literal&&spoken==null&&logical!=value);
                    Label(node,value,Paper,size,FontStyle.Bold,prefer?logical:null,literal);
                    RoyalAccountAccessible(node,logical,AccessibilityRole.StaticText,literal:true);
                }
                Button ActionCard(string title,float left,float lower,float right,float upper,Action action,bool accountMutation=false,string preferredLogical=null)
                {
                    Button button=null;
                    Action guarded=()=>
                    {
                        bool same=ReferenceEquals(hierarchy,_royalAccountAccessibility);
                        bool modal=_overlay==LobbyOverlay.RoyalAccount;
                        bool active=isActiveAndEnabled&&pane!=null&&pane.gameObject.activeInHierarchy;
                        bool enabled=button!=null&&button.gameObject.activeInHierarchy&&button.IsInteractable();
                        if(accountMutation?RoyalPanelInputPolicy.CanInvokeAccountMutation(same,modal,active,enabled,
                            ReferenceEquals(accountAtRender,_accountSnapshot),accountAtRender!=null):
                            RoyalPanelInputPolicy.CanInvokeAction(same,modal,active,enabled))action();
                    };
                    string spoken=_persian?preferredLogical??RoyalUiWords.Persian(title)??title:title;
                    button=Card(pane,title,null,left,lower,right,upper,guarded,preferredLogical:spoken==title?null:spoken);
                    RoyalAccountAccessible((RectTransform)button.transform,spoken,AccessibilityRole.Button,guarded);
                    return button;
                }
                if(_royalAccountArchive)
                {
                    // Read-only both online and offline. Never expose the
                    // account DTO, focus/claim or showcase mutation delegates.
                    Line("Season archive",.90f,.98f,38);
                    var archive=_royalArchive;
                    var actions=new List<Button>();
                    if(archive==null)Line("Archive unavailable",.45f,.64f,29);
                    else
                    {
                        Line(_royalArchiveFresh?"Read-only archive":"Cached archive · read-only",.80f,.89f,25);
                        Line(archive.ObservedAtUtc,.73f,.80f,19,literal:true);
                        if(archive.Entries.Count==0)Line("No past season progress",.45f,.64f,27);
                        else
                        {
                            _royalAccountIndex=Mathf.Clamp(_royalAccountIndex,0,archive.Entries.Count-1);
                            var entry=archive.Entries[_royalAccountIndex];
                            Line(entry.Season,.65f,.73f,28,literal:true);
                            Line(entry.TitleEn,.53f,.65f,34,_persian?entry.TitleFa:entry.TitleEn,true,literal:true);
                            Line("Fiction",.48f,.53f,18);
                            Line(entry.State,.40f,.48f,25);
                            Line(entry.Progress(_persian),.31f,.40f,30);
                            // Report the approved server access classification as
                            // historical information, not an offline action.
                            Line(entry.Access,.24f,.31f,22);
                            if(archive.Entries.Count>1)actions.Add(ActionCard("Next",.08f,.13f,.92f,.23f,
                                ()=>{_royalAccountIndex=(_royalAccountIndex+1)%archive.Entries.Count;RenderRoyalAccountPanel();}));
                        }
                    }
                    actions.Add(ActionCard("Back",.12f,.02f,.88f,.105f,BackFromRoyalAccount));
                    LinkVertical(actions.ToArray());_royalAccountFirst=actions[0];
                    _royalAccountRoot.gameObject.SetActive(true);Focus(_royalAccountFirst);UpdateRoyalAccountAccessibility();return;
                }
                if(_royalAccountPuzzle)
                {
                    RenderRoyalPuzzle(pane);return;
                }
                if(_royalAccountShowcase)
                {
                    Line("Showcase",.9f,.98f,38);
                    var settings=data?.Showcase;
                    var back=ActionCard("Back",.12f,.02f,.88f,.105f,BackFromRoyalAccount);
                    var actions=new List<Button>();
                    if(settings==null)Line("Progress and rewards are not live",.48f,.65f);
                    else
                    {
                        Line(settings.visible?"Showcase consent active":"Showcase hidden",.80f,.90f);
                        Line(RoyalUiWords.SelectedCount(settings.selected.Length,false),.72f,.80f,25,
                            _persian?RoyalUiWords.SelectedCount(settings.selected.Length,true):null,true);
                        var eligible=data.collections.Where(x=>x.completed&&x.ownedPieces.Length==x.pieces.Length).ToArray();
                        if(eligible.Length>0)
                        {
                            _royalAccountIndex=Mathf.Clamp(_royalAccountIndex,0,eligible.Length-1);
                            var chosen=eligible[_royalAccountIndex];
                            Line(chosen.titleEn,.58f,.72f,35,_persian?chosen.titleFa:chosen.titleEn,true,literal:true);
                            Line(settings.selected.Any(x=>x.Matches(chosen))?"Selected":"Not selected",.49f,.57f);
                            var selection=settings.Toggle(chosen);
                            if(selection!=null&&_modifyRoyalShowcase!=null)
                                actions.Add(ActionCard(settings.selected.Any(x=>x.Matches(chosen))?"Remove artwork":"Select and authorize artwork",
                                    .08f,.33f,.92f,.47f,()=>_modifyRoyalShowcase(accountAtRender,selection),true));
                            if(eligible.Length>1)actions.Add(ActionCard("Next",.08f,.23f,.92f,.32f,
                                ()=>{_royalAccountIndex=(_royalAccountIndex+1)%eligible.Length;RenderRoyalAccountPanel();}));
                        }
                        if(_modifyRoyalShowcase!=null)
                            actions.Add(ActionCard("Hide showcase",.08f,.12f,.92f,.22f,
                                ()=>_modifyRoyalShowcase(accountAtRender,Array.Empty<RoyalShowcaseKeySample>()),true));
                    }
                    actions.Add(back);LinkVertical(actions.ToArray());_royalAccountFirst=actions[0];
                    _royalAccountRoot.gameObject.SetActive(true);Focus(_royalAccountFirst);UpdateRoyalAccountAccessibility();return;
                }
                Line(_royalAccountHall?"Hall of Forgotten Kings":"The Broken Crown",.9f,.98f,38);
                var all=data?.collections.Where(c=>_royalAccountHall?c.collectionId!="CROWN_GOLD_01":c.collectionId=="CROWN_GOLD_01").ToArray()
                    ??Array.Empty<RoyalPlayerCollectionSample>();
                var exit=ActionCard("Royal Legacy",.12f,.02f,.88f,.105f,BackFromRoyalAccount);
                _royalAccountFirst=exit;
                if(all.Length==0)
                    Line(data==null?"Progress and rewards are not live":"No published collection",.45f,.67f);
                else
                {
                    _royalAccountIndex=Mathf.Clamp(_royalAccountIndex,0,all.Length-1);
                    var c=all[_royalAccountIndex];int pages=(c.pieces.Length+15)/16;
                    _royalPiecePage=Mathf.Clamp(_royalPiecePage,0,pages-1);
                    // Prefer supported Persian visual text; approved English is the bounded-renderer fallback.
                    Line(c.titleEn,.82f,.89f,30,_persian?c.titleFa:c.titleEn,true,literal:true);
                    Line("Fiction",.79f,.82f,18);
                    Line(c.State,.752f,.79f,21);
                    if(c.focused)
                    {
                        // Focus is a separate state label, not a suffix that
                        // can become an ambiguous mixed-direction progress run.
                        Line(c.Progress(_persian),.715f,.752f,24,left: _persian ? .07f : .50f,right: _persian ? .50f : .93f);
                        Line("Current focus",.715f,.752f,20,left: _persian ? .50f : .07f,right: _persian ? .93f : .50f);
                    }
                    else Line(c.Progress(_persian),.715f,.752f,24);
                    Line(RoyalUiWords.Availability(c,false),.655f,.715f,20,
                        _persian?RoyalUiWords.Availability(c,true):null,true);
                    var grid=Place(pane,"Owned slot grid",.08f,.37f,.92f,.65f);
                    for(int j=0;j<16&&_royalPiecePage*16+j<c.pieces.Length;j++)
                    {
                        int index=_royalPiecePage*16+j,col=j%4,row=j/4;
                        float x=.25f*(_persian?3-col:col),top=1f-row*.25f;
                        var tile=Place(grid,c.pieces[index],x+.015f,top-.235f,x+.235f,top-.015f);
                        Paint(tile,c.Owns(index)?Brass:Ink);
                        Label(Place(tile,"Slot state",.03f,.05f,.97f,.95f),
                            LobbyAccountPresentation.DisplayNumber(index+1,_persian)+(c.Owns(index)?" ✓":" —"),c.Owns(index)?Ink:Muted,26,FontStyle.Bold);
                        RoyalAccountAccessible(tile,RoyalUiWords.SlotOwnership(index+1,c.Owns(index),_persian),AccessibilityRole.StaticText);
                    }
                    var buttons=new System.Collections.Generic.List<Button>();
                    if(pages>1)buttons.Add(ActionCard(RoyalUiWords.Pager(_royalPiecePage+1,pages,true,false),.08f,.30f,.92f,.365f,
                        ()=>{_royalPiecePage=(_royalPiecePage+1)%pages;RenderRoyalAccountPanel();},
                        preferredLogical:RoyalUiWords.Pager(_royalPiecePage+1,pages,true,true)));
                    // An internal asset key is not a user-facing, approved
                    // artwork title. Show its cosmetic kind and exact claim state.
                    Line(c.rewardKind,.245f,.30f,22);
                    Line(c.claimStatus+" · cosmetic only",.19f,.245f,21,
                        _persian?RoyalUiWords.ClaimPersian(c.claimStatus):null,true);
                    if(data.claimCommandEnabled&&c.CanClaim&&_submitRoyalClaim!=null)
                        buttons.Add(ActionCard("Claim cosmetic",.08f,.11f,.53f,.185f,()=>_submitRoyalClaim(accountAtRender,c),true));
                    else if(c.canSelect&&!c.focused&&_submitRoyalFocus!=null)
                        buttons.Add(ActionCard("Set as focus",.08f,.11f,.53f,.185f,()=>_submitRoyalFocus(accountAtRender,c),true));
                    if(all.Length>1)buttons.Add(ActionCard(RoyalUiWords.Pager(_royalAccountIndex+1,all.Length,false,false),.55f,.11f,.92f,.185f,
                        ()=>{_royalAccountIndex=(_royalAccountIndex+1)%all.Length;_royalPiecePage=0;RenderRoyalAccountPanel();},
                        preferredLogical:RoyalUiWords.Pager(_royalAccountIndex+1,all.Length,false,true)));
                    buttons.Add(exit);LinkVertical(buttons.ToArray());_royalAccountFirst=buttons[0];
                }
                _royalAccountRoot.gameObject.SetActive(true);Focus(_royalAccountFirst);UpdateRoyalAccountAccessibility();
            }
            finally{_buildingPersian=old;}
        }
    }
}


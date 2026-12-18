using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Accessibility;
using UnityEngine.UI;

namespace Hokmnameh.Unity
{
    public sealed partial class PlayerLobbyView
    {
        private bool _royalAccountPuzzle,_hallBusy,_hallHintShown,_hallUnknown;
        private string _hallOwner;
        private RoyalHallSample _hallKey;
        private RoyalHallAttemptSample _hallReceipt;
        private readonly RoyalHallSequence _hallSequence=new RoyalHallSequence();
        private readonly RoyalHallSolvedFence _hallSolvedFence=new RoyalHallSolvedFence();
        internal void SetRoyalSessionScope(Guid scope)
        {
            _hallSolvedFence.SetScope(scope);
            // Scope changes are distinct from an absent transient snapshot.
            ResetRoyalPuzzle();
        }
        private Func<LobbyAccountSample,RoyalHallSample,string[],bool> _submitRoyalHall;
        internal void BindRoyalHall(Func<LobbyAccountSample,RoyalHallSample,string[],bool> action)=>_submitRoyalHall=action;
        private void ResetRoyalPuzzle()
        {
            _hallOwner=null;_hallKey=null;_hallReceipt=null;_hallBusy=_hallHintShown=_hallUnknown=false;_hallSequence.Clear();
        }
        private void SyncRoyalPuzzle(LobbyAccountSample snapshot)
        {
            var hall=snapshot?.royal?.Valid()==true?snapshot.royal.Hall:null;
            _hallSolvedFence.Observe(snapshot?.accountId,hall);
            if(!_royalAccountPuzzle)return;
            // A transient refresh hides all content. The receipt is scoped to the
            // same authenticated account AND exact immutable puzzle key below.
            if(snapshot==null){_hallSequence.Clear();_hallHintShown=false;_hallBusy=false;return;}
            if(hall==null||_hallOwner!=snapshot.accountId||_hallKey?.Same(hall)!=true)
            {
                ResetRoyalPuzzle();_hallOwner=snapshot.accountId;_hallKey=hall;
            }
            else if(hall.status!="Available"){_hallSequence.Clear();_hallHintShown=false;_hallBusy=false;_hallReceipt=null;_hallUnknown=false;}
            else { _hallUnknown=false;if(_hallReceipt?.status=="Solved")_hallReceipt=null; }
        }
        private void OpenRoyalPuzzle()
        {
            if(_overlay!=LobbyOverlay.Legacy)return;
            ResetRoyalPuzzle();_royalAccountPuzzle=true;_royalAccountArchive=false;_royalAccountHall=true;_royalAccountShowcase=false;
            SyncRoyalPuzzle(_accountSnapshot);_overlay=LobbyOverlay.RoyalAccount;ShowPage();RenderRoyalAccountPanel();
        }
        internal void ReceiveRoyalHallAttempt(Guid scope,LobbyAccountSample account,RoyalHallSample hall,RoyalHallAttemptSample receipt)
        {
            if(!_hallSolvedFence.IsScope(scope)||account?.royal?.Valid()!=true||!ReferenceEquals(account.royal.Hall,hall))return;
            // Keep a valid terminal receipt even if the puzzle pane was closed
            // while the authenticated request completed.
            _hallSolvedFence.Record(scope,account.accountId,hall,receipt);
            if(!_royalAccountPuzzle||_overlay!=LobbyOverlay.RoyalAccount||
                !ReferenceEquals(account,_accountSnapshot)||_hallOwner!=account.accountId||_hallKey?.Same(hall)!=true)return;
            _hallBusy=false;_hallSequence.Clear();_hallReceipt=receipt?.ValidFor(hall)==true?receipt:null;_hallUnknown=_hallReceipt==null;
            RenderRoyalAccountPanel();
        }
        private void RenderRoyalPuzzle(RectTransform pane)
        {
            var buttons=new List<Button>();
            var hierarchy=_royalAccountAccessibility;
            var accountAtRender=_accountSnapshot;
            bool CurrentPanel()=>RoyalPanelInputPolicy.CanInvokeAction(
                ReferenceEquals(hierarchy,_royalAccountAccessibility),_overlay==LobbyOverlay.RoyalAccount&&_royalAccountPuzzle,
                isActiveAndEnabled&&pane!=null&&pane.gameObject.activeInHierarchy,true);
            void Line(string value,float lo,float hi,int size=25,string spoken=null,bool approvedTranslation=false,bool literal=false)
            {
                var line=Place(pane,"Hall text",.06f,lo,.94f,hi);
                string logical=RoyalUiWords.ResolveLabel(value,spoken,_persian,literal,_royalAccountFaNames);
                bool prefer=_persian&&(approvedTranslation||!literal&&spoken==null&&logical!=value);
                Label(line,value,Paper,size,FontStyle.Bold,prefer?logical:null,literal);
                RoyalAccountAccessible(line,logical,AccessibilityRole.StaticText,literal:true);
            }
            Button Act(string title,float x0,float y0,float x1,float y1,Action action,bool enabled=true)
            {
                Button b=null;
                Action guarded=()=>
                {
                    if(RoyalPanelInputPolicy.CanInvokeAction(ReferenceEquals(hierarchy,_royalAccountAccessibility),
                        _overlay==LobbyOverlay.RoyalAccount&&_royalAccountPuzzle,CurrentPanel(),
                        b!=null&&b.IsInteractable()&&b.gameObject.activeInHierarchy))action();
                };
                string spoken=_persian?RoyalUiWords.Persian(title)??title:title;
                b=Card(pane,title,null,x0,y0,x1,y1,guarded,preferredLogical:spoken==title?null:spoken);buttons.Add(b);
                b.interactable=enabled;
                RoyalAccountAccessible((RectTransform)b.transform,spoken,
                    enabled?AccessibilityRole.Button:AccessibilityRole.StaticText,enabled?guarded:null);return b;
            }
            Line("Secret room",.90f,.98f,36);
            var hall=RoyalAccountData?.Hall;
            if(hall==null)Line("Progress and rewards are not live",.45f,.65f);
            else if(hall.status=="Locked")
            {
                Line("Locked",.78f,.89f,34);
                Line("Restore the Crown and all three portraits",.61f,.78f);
                Line(LobbyAccountPresentation.DisplayNumber(hall.completed,_persian)+" / 4",.48f,.60f);
                Line(LobbyAccountPresentation.DisplayNumber(hall.clues,_persian)+" / 3",.37f,.48f);
            }
            else if(hall.status=="Solved")
            {
                Line("View puzzle result",.77f,.89f,32);
                Line("Solved",.60f,.77f,34);
                Line(hall.rewardStatus+" · cosmetic only",.44f,.59f,25,
                    _persian?RoyalUiWords.ClaimPersian(hall.rewardStatus):null,true);
            }
            else
            {
                bool Current()=>CurrentPanel()&&accountAtRender!=null&&ReferenceEquals(accountAtRender,_accountSnapshot)&&
                    ReferenceEquals(RoyalAccountData?.Hall,hall);
                bool AwaitingSolved()=>_hallSolvedFence.Pending(accountAtRender?.accountId,hall);
                bool CanEdit()=>Current()&&!_hallBusy&&!_hallUnknown&&_hallReceipt?.status!="Solved"&&!AwaitingSolved();
                void Add(string symbol)
                {
                    if(CanEdit()&&_hallSequence.Add(symbol)){_hallReceipt=null;RenderRoyalAccountPanel();}
                }
                Line("Choose symbols in order, or drag to the sequence",.81f,.89f,22);
                var drop=Place(pane,"Sequence drop region",.08f,.56f,.92f,.72f);
                Paint(drop,Ink);
                var chosen=_hallSequence.Values;
                for(int i=0;i<3;i++)
                {
                    int col=RoyalPanelInputPolicy.VisualColumn(i,_persian);float left=col/3f;
                    var slot=Place(drop,"Sequence slot",left+.015f,.09f,left+1f/3f-.015f,.91f);
                    bool occupied=i<chosen.Length;
                    Paint(slot,occupied?Brass:Muted);string symbol=occupied?chosen[i]:"Empty";
                    Label(slot,symbol,Ink,25,FontStyle.Bold,_persian?RoyalUiWords.Persian(symbol):null);
                    RoyalAccountAccessible(slot,RoyalPanelInputPolicy.SlotLabel(i,symbol,_persian),AccessibilityRole.StaticText);
                }
                if(CanEdit())
                    for(int i=0;i<hall.symbols.Length;i++)
                    {
                        string symbol=hall.symbols[i];// Card itself mirrors the logical coordinate in Persian.
                        float left=.08f+i*.28f;
                        bool available=Array.IndexOf(chosen,symbol)<0;
                        var b=Act(symbol,left,.73f,left+.265f,.805f,()=>Add(symbol),available);
                        if(available)b.gameObject.AddComponent<RoyalHallSymbolDrag>().Bind(drop,pane,()=>Add(symbol));
                    }
                if(_hallReceipt?.status=="Incorrect")
                {
                    Line("Sequence did not match",.47f,.555f);
                    Line("Try again without spending pieces or coins",.405f,.47f,22);
                }
                else if(_hallBusy||_hallUnknown||_hallReceipt?.status=="Solved"||AwaitingSolved())
                    Line("Progress and rewards are not live",.415f,.555f);
                else if(_hallHintShown)Line(hall.hintEn,.385f,.555f,23,_persian?hall.hintFa:hall.hintEn,true,literal:true);
                if(CanEdit())
                {
                    Act(_hallHintShown?"Hide clue":"Free clue",.08f,.27f,.49f,.38f,()=>
                    {if(!CanEdit())return;_hallReceipt=null;_hallHintShown=!_hallHintShown;RenderRoyalAccountPanel();});
                    Act("Clear sequence",.51f,.27f,.92f,.38f,()=>
                    {if(!CanEdit())return;_hallSequence.Clear();_hallReceipt=null;RenderRoyalAccountPanel();});
                    if(_hallSequence.Ready&&_submitRoyalHall!=null)
                        Act("Check sequence",.08f,.13f,.92f,.25f,()=>
                        {
                            if(!CanEdit()||!_hallSequence.Ready)return;
                            _hallBusy=true;
                            if(!_submitRoyalHall(accountAtRender,hall,_hallSequence.Values))_hallBusy=false;
                            RenderRoyalAccountPanel();
                        });
                }
            }
            // This action returns to the story preview, not the live Hall.
            Act("Back to story preview",.12f,.02f,.88f,.105f,BackFromRoyalAccount);
            buttons.RemoveAll(b=>!b.interactable);LinkVertical(buttons.ToArray());_royalAccountFirst=buttons[0];
            _royalAccountRoot.gameObject.SetActive(true);Focus(_royalAccountFirst);UpdateRoyalAccountAccessibility();
        }
    }
}

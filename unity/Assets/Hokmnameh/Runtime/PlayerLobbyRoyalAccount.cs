using System;
using System.Linq;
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
        private bool _royalAccountHall;
        private int _royalAccountIndex,_royalPiecePage;
        private Action<LobbyAccountSample,RoyalPlayerCollectionSample> _submitRoyalFocus,_submitRoyalClaim;
        private RoyalPlayerSample RoyalAccountData=>_accountSnapshot?.royal?.Valid()==true?_accountSnapshot.royal:null;
        internal void BindRoyalFocus(Action<LobbyAccountSample,RoyalPlayerCollectionSample> action,
            Action<LobbyAccountSample,RoyalPlayerCollectionSample> claim){_submitRoyalFocus=action;_submitRoyalClaim=claim;}
        private void OpenRoyalAccount(bool hall)
        {
            _royalAccountHall=hall;_royalAccountIndex=_royalPiecePage=0;
            _overlay=LobbyOverlay.RoyalAccount;ShowPage();RenderRoyalAccountPanel();
        }
        private void BackFromRoyalAccount()
        {
            if(_overlay!=LobbyOverlay.RoyalAccount)return;
            _overlay=LobbyOverlay.Legacy;ShowPage();
            Focus(_royalAccountHall?(_persian?_hallEntryFa:_hallEntry):(_persian?_crownEntryFa:_crownEntry));
        }
        private void ClearRoyalAccountPanel()
        {
            if(_royalAccountRoot!=null){_royalAccountRoot.gameObject.SetActive(false);Destroy(_royalAccountRoot.gameObject);}
            _royalAccountRoot=null;_royalAccountFirst=null;
        }
        private void RenderRoyalAccountPanel()
        {
            ClearRoyalAccountPanel();
            var old=_buildingPersian;
            try
            {
                var data=RoyalAccountData;
                _royalAccountRoot=OverlayFrame("Royal own account",_persian,out var pane);
                void Line(string value,float lower,float upper,int size=25)=>Label(Place(pane,"Server text",.07f,lower,.93f,upper),
                    value,Paper,size,FontStyle.Bold);
                Line(_royalAccountHall?"Hall of Forgotten Kings":"The Broken Crown",.9f,.98f,38);
                var all=data?.collections.Where(c=>_royalAccountHall?c.collectionId!="CROWN_GOLD_01":c.collectionId=="CROWN_GOLD_01").ToArray()
                    ??Array.Empty<RoyalPlayerCollectionSample>();
                var exit=Card(pane,"Royal Legacy",null,.12f,.02f,.88f,.105f,BackFromRoyalAccount);
                _royalAccountFirst=exit;
                if(all.Length==0)
                    Line(data==null?"Progress and rewards are not live":"No published collection",.45f,.67f);
                else
                {
                    _royalAccountIndex=Mathf.Clamp(_royalAccountIndex,0,all.Length-1);
                    var c=all[_royalAccountIndex];int pages=(c.pieces.Length+15)/16;
                    _royalPiecePage=Mathf.Clamp(_royalPiecePage,0,pages-1);
                    // Dynamic approved Persian metadata needs runtime shaping;
                    // until then use the approved English title, not broken RTL.
                    Line(c.titleEn+" · "+c.classificationEn,.79f,.89f,30);
                    Line(c.State+" · "+c.Progress(_persian)+(c.focused?" · Focus":""),.715f,.79f);
                    Line(c.period+" · "+(c.seasonId??c.lifecycle)+" · "+c.access,.655f,.715f,20);
                    var grid=Place(pane,"Owned slot grid",.08f,.37f,.92f,.65f);
                    for(int j=0;j<16&&_royalPiecePage*16+j<c.pieces.Length;j++)
                    {
                        int index=_royalPiecePage*16+j,col=j%4,row=j/4;
                        float x=.25f*(_persian?3-col:col),top=1f-row*.25f;
                        var tile=Place(grid,c.pieces[index],x+.015f,top-.235f,x+.235f,top-.015f);
                        Paint(tile,c.Owns(index)?Brass:Ink);
                        Label(Place(tile,"Slot state",.03f,.05f,.97f,.95f),
                            LobbyAccountPresentation.DisplayNumber(index+1,_persian)+(c.Owns(index)?" ✓":" —"),c.Owns(index)?Ink:Muted,26,FontStyle.Bold);
                    }
                    var buttons=new System.Collections.Generic.List<Button>();
                    if(pages>1)buttons.Add(Card(pane,"Pieces "+(_royalPiecePage+1)+"/"+pages,null,.08f,.30f,.92f,.365f,
                        ()=>{_royalPiecePage=(_royalPiecePage+1)%pages;RenderRoyalAccountPanel();}));
                    Line(c.rewardKind+" · "+c.rewardAsset,.245f,.30f,22);
                    Line(c.claimStatus+" · cosmetic only",.19f,.245f,21);
                    if(data.claimCommandEnabled&&c.CanClaim&&_submitRoyalClaim!=null)
                        buttons.Add(Card(pane,"Claim cosmetic",null,.08f,.11f,.53f,.185f,()=>_submitRoyalClaim(_accountSnapshot,c)));
                    else if(c.canSelect&&!c.focused&&_submitRoyalFocus!=null)
                        buttons.Add(Card(pane,"Select Focus",null,.08f,.11f,.53f,.185f,()=>_submitRoyalFocus(_accountSnapshot,c)));
                    if(all.Length>1)buttons.Add(Card(pane,"Next "+(_royalAccountIndex+1)+"/"+all.Length,null,.55f,.11f,.92f,.185f,
                        ()=>{_royalAccountIndex=(_royalAccountIndex+1)%all.Length;_royalPiecePage=0;RenderRoyalAccountPanel();}));
                    buttons.Add(exit);LinkVertical(buttons.ToArray());_royalAccountFirst=buttons[0];
                }
                _royalAccountRoot.gameObject.SetActive(true);Focus(_royalAccountFirst);
            }
            finally{_buildingPersian=old;}
        }
    }
}

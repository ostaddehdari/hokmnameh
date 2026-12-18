using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Accessibility;
using UnityEngine.UI;

namespace Hokmnameh.Unity
{
    public sealed partial class PlayerLobbyView
    {
        private RectTransform _socialRoot;
        private Button _socialFirst,_socialEntry,_socialEntryFa;
        private SocialPlayerQuery _socialQuery;
        private SocialPlayerData _socialData;
        private bool _socialLoading,_socialBusy,_socialUnconfirmed,_socialInvite;
        private string _socialInviteAlias="";
        private SocialPlayerCommand _socialConfirm;
        private Func<SocialPlayerCommand,bool> _submitSocial;
        internal void BindSocialPlayer(Func<SocialPlayerCommand,bool> submit)=>_submitSocial=submit;
        internal void FinishSocialCommand(SocialPlayerQuery query,bool success,SocialPlayerQuery after)
        {
            if(!ReferenceEquals(query,ActiveSocialQuery))return;
            SelectSocial(success?after:query.Again());_socialUnconfirmed=!success;RenderSocial();
        }
        private int _socialPageIndex;
        private SocialLeaderboardPresentation.Scope _socialScope;
        private SocialLeaderboardPresentation.Metric _socialMetric;
        private Texture2D _socialFaAtlas;
        private readonly Dictionary<string,RectInt> _socialFaRects=new Dictionary<string,RectInt>(StringComparer.Ordinal);
        private readonly Dictionary<string,string> _socialFaNames=new Dictionary<string,string>(StringComparer.Ordinal);
        private AccessibilityHierarchy _socialAccessibility;
        private readonly Vector3[] _socialCorners=new Vector3[4];

        internal SocialPlayerQuery ActiveSocialQuery=>_overlay==LobbyOverlay.Social?_socialQuery:null;
        private void LoadSocialLabels()
        {
            if(_socialFaAtlas!=null)return;
            _socialFaAtlas=Resources.Load<Texture2D>("Hokmnameh/SocialFa");
            if(!TryReadLabels(_socialFaAtlas,Resources.Load<TextAsset>("Hokmnameh/SocialFaRects"),_socialFaRects))_socialFaRects.Clear();
            var translations=Resources.Load<TextAsset>("Hokmnameh/SocialFaLabels");
            if(translations!=null)foreach(var line in translations.text.Split(new[]{'\n','\r'},StringSplitOptions.RemoveEmptyEntries))
            {int i=line.IndexOf('|');if(i>0)_socialFaNames[line.Substring(0,i)]=line.Substring(i+1);}
        }
        private string SocialSpeak(string value,bool literal=false)=>LobbyPresentationPolicy.ResolveUiLabel(value,_persian,literal,_socialFaNames);
        private void SocialAccessible(RectTransform control,string name,AccessibilityRole role,Func<bool> action=null)
        {
            var hierarchy=_socialAccessibility;
            if(hierarchy==null)return;
            var node=hierarchy.AddNode(name,null);node.role=role;
            node.frameGetter=()=>
            {
                if(!ReferenceEquals(hierarchy,_socialAccessibility)||_overlay!=LobbyOverlay.Social||
                    control==null||!control.gameObject.activeInHierarchy)return Rect.zero;
                control.GetWorldCorners(_socialCorners);
                Vector2 min=RectTransformUtility.WorldToScreenPoint(null,_socialCorners[0]);
                Vector2 max=RectTransformUtility.WorldToScreenPoint(null,_socialCorners[2]);
                return Rect.MinMaxRect(min.x,Screen.height-max.y,max.x,Screen.height-min.y);
            };
            if(action!=null)node.selected+=()=>
            {
                bool visible=control!=null&&control.gameObject.activeInHierarchy;
                bool enabled=visible&&control.TryGetComponent<Selectable>(out var selectable)&&selectable.isActiveAndEnabled&&selectable.IsInteractable();
                if(!LobbyPresentationPolicy.CanInvokeAccessibility(ReferenceEquals(hierarchy,_socialAccessibility),
                    _overlay==LobbyOverlay.Social,visible,enabled,
                    AssistiveSupport.isScreenReaderEnabled&&ReferenceEquals(AssistiveSupport.activeHierarchy,hierarchy)))return false;
                return action();
            };
        }
        private void UpdateSocialAccessibility()
        {
            if(_socialAccessibility==null)return;
            bool visible=_overlay==LobbyOverlay.Social&&_socialRoot!=null&&_socialRoot.gameObject.activeInHierarchy;
            if(visible&&AssistiveSupport.isScreenReaderEnabled)
            {
                if(AssistiveSupport.activeHierarchy!=_socialAccessibility)AssistiveSupport.activeHierarchy=_socialAccessibility;
            }
            else if(AssistiveSupport.activeHierarchy==_socialAccessibility)AssistiveSupport.activeHierarchy=null;
        }
        private void DestroySocialPanel()
        {
            if(_socialAccessibility!=null&&AssistiveSupport.activeHierarchy==_socialAccessibility)AssistiveSupport.activeHierarchy=null;
            _socialAccessibility=null;
            if(_socialRoot!=null){_socialRoot.gameObject.SetActive(false);Destroy(_socialRoot.gameObject);}
            _socialRoot=null;_socialFirst=null;
        }
        private void ClearSocialView()
        {
            DestroySocialPanel();_socialQuery=null;_socialData=null;_socialLoading=_socialBusy=_socialUnconfirmed=false;_socialConfirm=null;_socialInvite=false;_socialInviteAlias="";_socialPageIndex=0;
        }
        private void OpenSocial()
        {
            if(_overlay!=LobbyOverlay.Dashboard)return;
            _overlay=LobbyOverlay.Social;_socialScope=SocialLeaderboardPresentation.Scope.Country;
            _socialMetric=SocialLeaderboardPresentation.Metric.Cups;
            ShowPage();SelectSocial(SocialPlayerQuery.List(SocialPlayerPage.Friends));
        }
        private void BackFromSocial()
        {
            if(_overlay!=LobbyOverlay.Social)return;
            _overlay=LobbyOverlay.Dashboard;ShowPage();Focus(_persian?_socialEntryFa:_socialEntry);
        }
        private void SelectSocial(SocialPlayerQuery query)
        {
            if(query==null||_overlay!=LobbyOverlay.Social)return;
            _socialQuery=query;_socialData=null;_socialPageIndex=0;_socialLoading=true;_socialBusy=_socialUnconfirmed=false;_socialConfirm=null;_socialInvite=false;_socialInviteAlias="";RenderSocial();
        }
        internal void ReceiveSocial(SocialPlayerQuery query,SocialPlayerData data,bool loading)
        {
            if(_overlay!=LobbyOverlay.Social||!ReferenceEquals(query,_socialQuery)||query==null||
                data!=null&&!ReferenceEquals(data.Query,query))return;
            if(ReferenceEquals(data,_socialData)&&loading==_socialLoading&&!_socialBusy)return;
            _socialData=data;_socialLoading=loading;_socialBusy=false;_socialConfirm=null;_socialInvite=false;_socialInviteAlias="";_socialPageIndex=0;RenderSocial();
        }
        private void RenderSocial()
        {
            DestroySocialPanel();
            if(_overlay!=LobbyOverlay.Social||_socialQuery==null)return;
            bool previous=_buildingPersian;
            try
            {
                LoadSocialLabels();_socialAccessibility=new AccessibilityHierarchy();
                _socialRoot=OverlayFrame("Social",_persian,out var pane);
                var query=_socialQuery;var data=_socialData;var buttons=new List<Button>();var hierarchy=_socialAccessibility;
                void Line(string label,float x0,float y0,float x1,float y1,int size=22,string spoken=null,bool literal=false)
                {
                    // Place coordinates are mirrored consistently with Card.
                    var node=Place(pane,"Social label",_persian?1-x1:x0,y0,_persian?1-x0:x1,y1);
                    string logical=SocialSpeak(label,literal);
                    Label(node,label,Paper,size,FontStyle.Bold,logical==label?null:logical,literal);
                    SocialAccessible(node,spoken??logical,AccessibilityRole.StaticText);
                }
                bool CurrentControl(Selectable control)
                {
                    return LobbyPresentationPolicy.CanInvokeSocialControl(
                        ReferenceEquals(hierarchy,_socialAccessibility),_overlay==LobbyOverlay.Social,
                        pane!=null&&pane.gameObject.activeInHierarchy&&control!=null&&control.gameObject.activeInHierarchy,
                        control!=null&&control.isActiveAndEnabled&&control.IsInteractable(),
                        ReferenceEquals(query,_socialQuery),ReferenceEquals(data,_socialData));
                }
                Button Act(string label,float x0,float y0,float x1,float y1,Action action,string spoken=null,bool literal=false)
                {
                    Button button=null;
                    bool Guarded()
                    {
                        if(!CurrentControl(button))return false;
                        action();return true;
                    }
                    string logical=SocialSpeak(label,literal);
                    button=Card(pane,label,null,x0,y0,x1,y1,()=>Guarded(),logical==label?null:logical,literal);buttons.Add(button);
                    SocialAccessible((RectTransform)button.transform,spoken??logical,AccessibilityRole.Button,Guarded);
                    return button;
                }
                string RelLabel(SocialRelationshipRow r)=>r.blockedByMe?"Blocked":r.connection=="incoming"?"Incoming":
                    r.connection=="outgoing"?"Outgoing":r.connection=="friends"?"Friend":"No connection";
                string Role(string role)=>role=="leader"?"Leader":role=="invitee"?"Invitation":"Member";
                void NextPage(int n,int size,Action more=null)
                {
                    int pages=Math.Max(1,(n+size-1)/size);
                    if(_socialPageIndex>0)Act("Previous",.05f,.135f,.32f,.222f,()=>{_socialPageIndex--;RenderSocial();});
                    Line(ProfileHudText.StatNumber(_socialPageIndex+1,_persian)+" / "+ProfileHudText.StatNumber(pages,_persian),.34f,.135f,.66f,.222f,23,literal:true);
                    if(_socialPageIndex+1<pages)Act("Next",.68f,.135f,.95f,.222f,()=>{_socialPageIndex++;RenderSocial();});
                    else if(more!=null)Act("More",.68f,.135f,.95f,.222f,more);
                }
                void Command(SocialPlayerCommand command,float x0,float y0,float x1,float y1)
                {
                    if(command==null||_submitSocial==null)return;
                    Act(command.Label,x0,y0,x1,y1,()=>
                    {
                        if(!ReferenceEquals(command.Source,_socialData))return;
                        _socialConfirm=command;RenderSocial();
                    });
                }
                if(_socialInvite)
                {
                    Line("Invite friend",.08f,.79f,.92f,.94f,35);
                    Line("Public alias",.08f,.65f,.92f,.76f,26);
                    var node=Place(pane,"Public alias field",.08f,.46f,.92f,.61f);Paint(node,Ink).raycastTarget=true;
                    var input=node.gameObject.AddComponent<InputField>();input.characterLimit=36;input.lineType=InputField.LineType.SingleLine;
                    var text=Place(node,"Alias value",.04f,.08f,.96f,.92f).gameObject.AddComponent<Text>();
                    text.font=_font;text.fontSize=23;text.color=Paper;text.supportRichText=false;text.alignment=TextAnchor.MiddleCenter;
                    input.textComponent=text;input.SetTextWithoutNotify(_socialInviteAlias);
                    input.onValueChanged.AddListener(value=>
                    {
                        if(CurrentControl(input)&&_socialInvite)_socialInviteAlias=value;
                    });
                    SocialAccessible(node,SocialSpeak("Public alias"),AccessibilityRole.Button,()=>
                    {
                        if(!CurrentControl(input)||!_socialInvite)return false;
                        input.ActivateInputField();return true;
                    });
                    Act("Confirm",.06f,.25f,.48f,.38f,()=>
                    {
                        var command=SocialPlayerCommand.Invite(_socialData,_socialInviteAlias.Trim());
                        if(command==null){_socialUnconfirmed=true;RenderSocial();return;}
                        _socialInvite=false;_socialConfirm=command;_socialInviteAlias="";RenderSocial();
                    });
                    Act("Cancel",.52f,.25f,.94f,.38f,()=>{_socialInvite=false;_socialInviteAlias="";RenderSocial();});
                    if(_socialUnconfirmed)Line("Command unconfirmed",.08f,.15f,.92f,.23f,19);
                    Act("Back to dashboard",.12f,.02f,.88f,.115f,BackFromSocial);
                    LinkVertical(buttons.ToArray());input.navigation=new Navigation{mode=Navigation.Mode.Explicit,selectOnDown=buttons[0]};
                    var firstNavigation=buttons[0].navigation;firstNavigation.selectOnUp=input;buttons[0].navigation=firstNavigation;
                    _socialFirst=buttons[0];_socialRoot.gameObject.SetActive(true);Focus(_socialFirst);UpdateSocialAccessibility();return;
                }
                if(_socialConfirm!=null||_socialBusy)
                {
                    Line(_socialBusy?"Loading":"Confirm action",.08f,.79f,.92f,.94f,35);
                    if(!_socialBusy)
                    {
                        var command=_socialConfirm;Line(command.Label,.08f,.56f,.92f,.72f,30);
                        Act("Confirm",.06f,.32f,.48f,.46f,()=>
                        {
                            if(!ReferenceEquals(command.Source,_socialData))return;
                            _socialBusy=true;_socialConfirm=null;
                            if(!_submitSocial(command)){_socialBusy=false;_socialData=null;_socialUnconfirmed=true;}
                            else _socialData=null;
                            RenderSocial();
                        });
                        Act("Cancel",.52f,.32f,.94f,.46f,()=>{_socialConfirm=null;_socialInvite=false;_socialInviteAlias="";RenderSocial();});
                    }
                    Act("Back to dashboard",.12f,.02f,.88f,.115f,BackFromSocial);
                    LinkVertical(buttons.ToArray());_socialFirst=buttons[0];_socialRoot.gameObject.SetActive(true);
                    Focus(_socialFirst);UpdateSocialAccessibility();return;
                }
                Line("Social",.06f,.94f,.94f,.99f,36);
                Act("Friends",.04f,.84f,.34f,.93f,()=>SelectSocial(SocialPlayerQuery.List(SocialPlayerPage.Friends)));
                Act("Clubs",.35f,.84f,.65f,.93f,()=>SelectSocial(SocialPlayerQuery.List(SocialPlayerPage.Clubs)));
                Act("Rankings",.66f,.84f,.96f,.93f,()=>SelectSocial(SocialPlayerQuery.Rankings(_socialScope,_socialMetric)));
                if(query.Page==SocialPlayerPage.Rankings)
                {
                    string[] scopes={"Country","Province","City"};string[] metrics={"Cups","Wins","Win rate"};
                    for(int i=0;i<3;i++)
                    {
                        int index=i;float left=.04f+i*.31f;
                        Act(scopes[i],left,.743f,left+.30f,.827f,()=>{_socialScope=(SocialLeaderboardPresentation.Scope)index;
                            SelectSocial(SocialPlayerQuery.Rankings(_socialScope,_socialMetric));},SocialSpeak(scopes[i])+(i==(int)_socialScope?(_persian?"، انتخاب شده":" (selected)"):""));
                        Act(metrics[i],left,.646f,left+.30f,.73f,()=>{_socialMetric=(SocialLeaderboardPresentation.Metric)index;
                            SelectSocial(SocialPlayerQuery.Rankings(_socialScope,_socialMetric));},SocialSpeak(metrics[i])+(i==(int)_socialMetric?(_persian?"، انتخاب شده":" (selected)"):""));
                    }
                    Line(scopes[(int)_socialScope],.06f,.586f,.39f,.637f,20);
                    Line(metrics[(int)_socialMetric],.40f,.586f,.72f,.637f,20);
                    if(data?.Board is { } board)
                    {
                        Line(board.seasonId,.73f,.586f,.95f,.637f,19,literal:true);
                        if(board.rows.Length==0)Line("No results",.08f,.33f,.92f,.54f);
                        else
                        {
                            string[] heads={"Rank","Player","Cups","Wins","Win rate"};
                            float[] edges={.04f,.15f,.43f,.62f,.77f,.96f};
                            for(int j=0;j<heads.Length;j++)Line(heads[j],edges[j],.526f,edges[j+1],.58f,19);
                            const int size=3;int offset=_socialPageIndex*size;
                            for(int i=0;i<size&&offset+i<board.rows.Length;i++)
                            {
                                var row=board.rows[offset+i];var display=row.Format(_persian);float hi=.52f-i*.083f,lo=hi-.08f;
                                Line(display.Rank,edges[0],lo,edges[1],hi,literal:true);
                                // Dynamic shaping is unaccepted: avoid broken RTL on the
                                // visual nickname, retain the authorized spoken nickname.
                                string name=System.Linq.Enumerable.All(row.nickname,c=>c<128)?row.nickname:SocialPlayerData.ShortAlias(row.publicProfileId);
                                Act(name,edges[1],lo,edges[2],hi,()=>SelectSocial(SocialPlayerQuery.Detail(SocialPlayerPage.Relationship,row.publicProfileId)),row.nickname,literal:true);
                                Line(display.Cups,edges[2],lo,edges[3],hi,literal:true);Line(display.Wins,edges[3],lo,edges[4],hi,literal:true);
                                Line(display.WinRate,edges[4],lo,edges[5],hi,literal:true);
                            }
                            if(board.truncated)Line("Top 100 only",.08f,.235f,.92f,.27f,18);
                            NextPage(board.rows.Length,size);
                        }
                    }
                    else Line(_socialLoading?"Loading":"Verified data is unavailable",.08f,.31f,.92f,.55f);
                }
                else if(query.Page==SocialPlayerPage.Friends||query.Page==SocialPlayerPage.Clubs)
                {
                    bool friends=query.Page==SocialPlayerPage.Friends;
                    Line(friends?"Relationships":"Your clubs",.06f,.749f,.60f,.829f,26);
                    if(!friends)Act("Club consent",.60f,.748f,.96f,.829f,()=>SelectSocial(SocialPlayerQuery.Consent()));
                    if(data==null)Line(_socialLoading?"Loading":"Verified data is unavailable",.08f,.36f,.92f,.61f);
                    else
                    {
                        int length=friends?data.Friends.Length:data.Clubs.Length;
                        if(length==0)Line("No results",.08f,.36f,.92f,.61f);
                        const int size=4;int offset=_socialPageIndex*size;
                        for(int i=0;i<size&&offset+i<length;i++)
                        {
                            float hi=.74f-i*.118f,lo=hi-.105f;
                            if(friends)
                            {
                                var row=data.Friends[offset+i];
                                Act(SocialPlayerData.ShortAlias(row.publicProfileId),.05f,lo,.59f,hi,
                                    ()=>SelectSocial(SocialPlayerQuery.Detail(SocialPlayerPage.Relationship,row.publicProfileId)),row.publicProfileId,literal:true);
                                Line(RelLabel(row),.61f,lo,.95f,hi,22);
                            }
                            else
                            {
                                var row=data.Clubs[offset+i];
                                Act(row.name,.05f,lo,.65f,hi,()=>SelectSocial(SocialPlayerQuery.Detail(SocialPlayerPage.Club,row.clubId)),literal:true);
                                Line(Role(row.role),.67f,lo,.95f,hi,22);
                            }
                        }
                        if(length>0)
                        {
                            string tail=friends?data.Friends[length-1].publicProfileId:data.Clubs[length-1].clubId;
                            NextPage(length,size,length==SocialPlayerQuery.PageLimit?(Action)(()=>SelectSocial(SocialPlayerQuery.List(query.Page,tail))):null);
                        }
                        if(query.Key!=null&&_socialPageIndex==0)Act("First page",.05f,.135f,.32f,.222f,()=>SelectSocial(SocialPlayerQuery.List(query.Page)));
                    }
                }
                else if(query.Page==SocialPlayerPage.Relationship)
                {
                    Line("Relationship",.08f,.70f,.92f,.82f,27);
                    if(data?.Relationship is { } row)
                    {
                        Line("Public alias",.08f,.59f,.92f,.69f);
                        Line(row.publicProfileId,.04f,.48f,.96f,.58f,18,literal:true);
                        Line(RelLabel(row),.08f,.39f,.92f,.47f,30);
                        string first=row.blockedByMe?"unblock":row.connection=="none"?"request":row.connection=="incoming"?"accept":
                            row.connection=="outgoing"?"cancel":"remove";
                        Command(SocialPlayerCommand.Friend(data,first),.05f,.27f,.49f,.38f);
                        if(!row.blockedByMe)Command(SocialPlayerCommand.Friend(data,row.connection=="incoming"?"decline":"block"),.51f,.27f,.95f,.38f);
                    }
                    else Line(_socialLoading?"Loading":"Verified data is unavailable",.08f,.36f,.92f,.60f);
                    Act("Back to friends",.12f,.135f,.88f,.222f,()=>SelectSocial(SocialPlayerQuery.List(SocialPlayerPage.Friends)));
                }
                else if(query.Page==SocialPlayerPage.ClubConsent)
                {
                    Line("Club consent",.08f,.70f,.92f,.82f,27);
                    Line(data?.Consent!=null?(data.Consent.enabled?"Opted in":"Not opted in"):_socialLoading?"Loading":"Verified data is unavailable",
                         .08f,.38f,.92f,.62f,26);
                    if(data?.Consent!=null)
                    {
                        Command(SocialPlayerCommand.Consent(data,!data.Consent.enabled),.06f,.265f,.58f,.385f);
                        if(data.Consent.enabled)Command(SocialPlayerCommand.CreateClub(data),.60f,.265f,.95f,.385f);
                    }
                    Act("Back to clubs",.12f,.135f,.88f,.222f,()=>SelectSocial(SocialPlayerQuery.List(SocialPlayerPage.Clubs)));
                }
                else
                {
                    if(data?.Club is { } club)
                    {
                        Line(club.name,.08f,.74f,.92f,.83f,30,literal:true);Line(Role(club.role),.08f,.65f,club.role=="leader"?.58f:.92f,.73f,25);
                        if(club.role=="invitee")
                        {
                            Line("Invitation",.08f,.45f,.92f,.64f,32);
                            Command(SocialPlayerCommand.Club(data,"accept"),.06f,.28f,.48f,.405f);
                            Command(SocialPlayerCommand.Club(data,"decline"),.52f,.28f,.94f,.405f);
                        }
                        else
                        {
                            Line("Members",.08f,.58f,.54f,.64f,24);
                            Command(SocialPlayerCommand.Club(data,"leave"),.56f,.58f,.94f,.64f);
                            if(club.role=="leader"&&_submitSocial!=null)
                                Act("Invite friend",.60f,.65f,.94f,.73f,()=>{_socialInvite=true;_socialInviteAlias="";_socialUnconfirmed=false;RenderSocial();});
                            int offset=_socialPageIndex*3;
                            for(int i=0;i<3&&i+offset<club.members.Length;i++)
                            {
                                var member=club.members[offset+i];float hi=.57f-i*.092f,lo=hi-.088f;
                                Line(SocialPlayerData.ShortAlias(member.publicProfileId),.08f,lo,.58f,hi,23,member.publicProfileId,literal:true);
                                Line(Role(member.role),.60f,lo,.92f,hi,23);
                            }
                            if(club.members.Length>0)NextPage(club.members.Length,3);
                        }
                    }
                    else Line(_socialLoading?"Loading":"Verified data is unavailable",.08f,.36f,.92f,.60f);
                }
                if(_socialUnconfirmed)Line("Command unconfirmed",.08f,.116f,.92f,.133f,16);
                Act("Refresh",.05f,.02f,.48f,.115f,()=>SelectSocial(query.Again()));
                Act("Back to dashboard",.51f,.02f,.95f,.115f,BackFromSocial);
                LinkVertical(buttons.ToArray());_socialFirst=buttons[0];
                _socialRoot.gameObject.SetActive(true);Focus(_socialFirst);UpdateSocialAccessibility();
            }
            finally{_buildingPersian=previous;}
        }
    }
}
